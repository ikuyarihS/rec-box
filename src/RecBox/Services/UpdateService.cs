using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using RecBox.Core;
using Velopack;
using Velopack.Sources;

namespace RecBox.Services;

/// <summary>
/// Velopack auto-update from GitHub Releases: checks the feed, downloads in the background, restarts on request.
/// Setup.exe installs and the Portable zip both update this way. A copy Velopack does not manage (a bare
/// publish folder) only learns that a newer release exists and gets a link to its page.
/// </summary>
public sealed class UpdateService
{
    public const string DefaultFeed = "https://github.com/ikuyarihS/rec-box";

    private UpdateManager? _manager;
    private UpdateInfo? _pending;
    private string? _url;

    public static string? BakedFeedUrl =>
        Assembly.GetEntryAssembly()?.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == "UpdateUrl")?.Value is { Length: > 0 } url ? url : null;

    /// <summary>settings.json UpdateUrl, else the feed baked in at build time, else the RecBox GitHub repo.</summary>
    public static string FeedUrl(string? overrideUrl) =>
        overrideUrl is { Length: > 0 } ? overrideUrl : BakedFeedUrl ?? DefaultFeed;

    public string CurrentVersion
    {
        get
        {
            try
            {
                if (_manager?.IsInstalled == true && _manager.CurrentVersion is { } v) return v.ToString();
            }
            catch { }
            return Program.AppVersion;
        }
    }

    public bool UpdateReady => _pending is not null;

    /// <summary>Set when a newer release exists that this copy cannot install by itself.</summary>
    public string? ReleasePageUrl { get; private set; }

    public void Configure(string? overrideUrl)
    {
        var url = FeedUrl(overrideUrl);
        _url = url;
        _manager = null;
        _pending = null;
        ReleasePageUrl = null;
        try
        {
            IUpdateSource source = IsGithub(url)
                ? new GithubSource(url, null, false)
                : new SimpleWebSource(url);
            _manager = new UpdateManager(source);
            Log.Info($"update feed {url} (installed={_manager.IsInstalled}, portable={_manager.IsPortable})");
        }
        catch (Exception ex)
        {
            Log.Error($"update feed {url} unusable", ex);
        }
    }

    private static bool IsGithub(string url) => url.Contains("github.com", StringComparison.OrdinalIgnoreCase);

    private Task<string>? _running;

    /// <summary>Download progress 0-100 of the update being fetched, raised on a worker thread; -1 when it ends.</summary>
    public event Action<string, int>? Downloading;

    /// <summary>
    /// Returns a short status line for the settings page. One check at a time: "Check now" pressed while the start-up
    /// check is still downloading waits for that check (a second Velopack run fails on its lock file, which 1.3.0
    /// showed as "could not reach the update server"). A downloaded update is not checked again.
    /// </summary>
    public Task<string> CheckAndDownloadAsync()
    {
        if (_running is { IsCompleted: false } running) return running;
        if (_pending is not null) return Task.FromResult(Loc.F("upd_ready", _pending.TargetFullRelease.Version));
        return _running = CheckOnceAsync();
    }

    private async Task<string> CheckOnceAsync()
    {
        ReleasePageUrl = null;
        if (_manager is null) return Loc.T("upd_no_feed");
        Log.Info($"update check: feed {_url}, current {CurrentVersion}, installed={_manager.IsInstalled}");
        if (!_manager.IsInstalled) return await CheckReleasePageAsync();
        try
        {
            var info = await _manager.CheckForUpdatesAsync();
            if (info is null)
            {
                Log.Info("update check: up to date");
                return Loc.F("upd_latest", CurrentVersion);
            }
            Log.Info($"update check: {info.TargetFullRelease.Version} available, downloading");
            var version = info.TargetFullRelease.Version.ToString();
            Downloading?.Invoke(version, 0);
            try { await _manager.DownloadUpdatesAsync(info, p => Downloading?.Invoke(version, p)); }
            finally { Downloading?.Invoke(version, -1); }
            _pending = info;
            Log.Info($"update {info.TargetFullRelease.Version} downloaded");
            return Loc.F("upd_ready", info.TargetFullRelease.Version);
        }
        catch (Velopack.Exceptions.AcquireLockFailedException ex)
        {
            // another RecBox (or its updater) holds Velopack's lock: not a network problem
            Log.Warn($"update check: another update is running ({ex.Message})");
            return Loc.T("upd_busy");
        }
        catch (Exception ex)
        {
            Log.Error("update check failed", ex);
            return Loc.T("upd_unreachable");
        }
    }

    /// <summary>Not a Velopack-managed copy: ask GitHub for the latest release and offer its page.</summary>
    private async Task<string> CheckReleasePageAsync()
    {
        if (_url is null || !IsGithub(_url)) return Loc.T("upd_installed_only");
        try
        {
            var parts = new Uri(_url).AbsolutePath.Trim('/').Split('/');
            if (parts.Length < 2) return Loc.T("upd_installed_only");
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("RecBox-updater");
            http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
            using var doc = JsonDocument.Parse(await http.GetStringAsync($"https://api.github.com/repos/{parts[0]}/{parts[1]}/releases/latest"));
            var tag = doc.RootElement.GetProperty("tag_name").GetString() ?? "";
            var page = doc.RootElement.TryGetProperty("html_url", out var h) ? h.GetString() : null;
            if (IsNewer(tag, CurrentVersion))
            {
                ReleasePageUrl = page ?? $"{_url.TrimEnd('/')}/releases/latest";
                Log.Info($"update check (not installed): {tag} available at {ReleasePageUrl}");
                return Loc.F("upd_new_on_page", tag.TrimStart('v'));
            }
            Log.Info($"update check (not installed): latest is {tag}, up to date");
            return Loc.F("upd_latest", CurrentVersion);
        }
        catch (Exception ex)
        {
            Log.Error("update check (release page) failed", ex);
            return Loc.T("upd_github_unreachable");
        }
    }

    public static bool IsNewer(string tag, string current)
    {
        static Version? Parse(string s) =>
            Version.TryParse(s.Trim().TrimStart('v', 'V').Split('-', '+')[0], out var v) ? v : null;
        var latest = Parse(tag);
        var mine = Parse(current);
        return latest is not null && (mine is null || latest > mine);
    }

    public void RestartToApply()
    {
        if (_manager is null || _pending is null) return;
        Log.Info($"restarting to apply update {_pending.TargetFullRelease.Version}");
        _manager.ApplyUpdatesAndRestart(_pending.TargetFullRelease);
    }
}
