using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace RecBox.Core.Coaching;

/// <summary>A provider that can start its model session before the first wake, so the first cue pays no cold start.</summary>
public interface ICoachWarm
{
    void Warm(string system);
}

/// <summary>A provider that counts its real model calls (one wake can be a session turn plus a plain call).</summary>
public interface ICoachCallStats
{
    /// <summary>Real model calls: session turns plus plain calls, answered or failed.</summary>
    int ModelCalls { get; }
    /// <summary>Model calls that failed (a session turn that failed or ran out of time, a plain call that failed).</summary>
    int FailedCalls { get; }
    /// <summary>Wakes answered by a plain call because no session could answer.</summary>
    int Fallbacks { get; }
}

/// <summary>One running model conversation: a line in, lines out (a Claude Code process, or a fake in tests).</summary>
public interface ICoachPipe : IDisposable
{
    bool Alive { get; }
    Task SendAsync(string line, CancellationToken ct);
    /// <summary>The next output line, null when the conversation ended.</summary>
    Task<string?> ReadLineAsync(CancellationToken ct);
}

/// <summary>
/// The kit's coach session (1.3.5): one Claude Code process kept running in stream-json mode, so a wake is one more
/// turn of a warm conversation instead of a cold start. A warm standby is started beside it; a session that died,
/// expired (<see cref="MaxAge"/>) or had <see cref="TurnsPerSession"/> turns (its context grows with every turn) is
/// replaced by the standby, never by a cold start in the meeting. If the session fails mid-turn, that wake is answered
/// by one plain Claude Code call (the 1.3.4 way), so a broken session never loses a wake. A failed session is respawned
/// with backoff, as the kit's listener does (<see cref="RespawnBase"/> doubling up to <see cref="RespawnMax"/>), and never
/// given up for the rest of the recording: only a wake that finds no session (the one that failed, or one in the backoff
/// wait) is a plain call. One wake has one deadline (the caller's call limit): a session turn may take
/// <see cref="TurnTimeout"/>, the plain call that answers it only what is left of that deadline. Sessions open
/// only after <see cref="Warm"/> for that system prompt (the coach); a call with another prompt, or on a provider never
/// warmed (the translator), is one plain call and starts nothing.
/// </summary>
public sealed class ClaudeStreamProvider : ICoachProvider, ICoachWarm, ICoachCallStats, IDisposable
{
    public const int TurnsPerSession = 10;
    public static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(30);

    private readonly ICoachProvider _once;
    private readonly Func<string, ICoachPipe> _start;
    private readonly object _gate = new();
    private string? _system;
    private Session? _live;
    private Task<Session?>? _spare;
    private bool _closed;
    private int _started;
    private int _fallbacks;
    private int _failures;
    /// <summary>No session is taken before this time of <see cref="_clock"/> (the respawn backoff after a failure).</summary>
    private TimeSpan _retryAt;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private int _turns;
    private int _failedCalls;
    /// <summary>Cancelled when the provider is closed (pause, Stop): ends a plain call that answers a timed-out session.</summary>
    private CancellationTokenSource _closing = new();

    private sealed class Session(ICoachPipe pipe)
    {
        public ICoachPipe Pipe { get; } = pipe;
        public int Turns;
        public Stopwatch Age { get; } = Stopwatch.StartNew();
        public bool Usable => Pipe.Alive && Turns < TurnsPerSession && Age.Elapsed < MaxAge;
    }

    public ClaudeStreamProvider(string exe, string model)
        : this(new ClaudeCliProvider(exe, model), system => ClaudeProcessPipe.Start(exe, model, system)) { }

    /// <param name="once">Answers a wake when no session can (the plain one-call provider).</param>
    /// <param name="start">Starts one session for a system prompt.</param>
    public ClaudeStreamProvider(ICoachProvider once, Func<string, ICoachPipe> start)
    {
        _once = once;
        _start = start;
    }

    public string Name => _once.Name;
    public string Model => _once.Model;
    public bool IsLocal => _once.IsLocal;
    /// <summary>Sessions started so far (the warm one and every standby).</summary>
    public int SessionsStarted => Volatile.Read(ref _started);
    /// <summary>Wakes answered by a plain call because no session could answer.</summary>
    public int Fallbacks => Volatile.Read(ref _fallbacks);
    /// <summary>Turns sent to a session (answered or failed).</summary>
    public int SessionTurns => Volatile.Read(ref _turns);
    /// <summary>Real model calls: session turns plus plain calls.</summary>
    public int ModelCalls => SessionTurns + Fallbacks;
    /// <summary>Model calls that failed (a session turn that failed or ran out of time, a plain call that failed).</summary>
    public int FailedCalls => Volatile.Read(ref _failedCalls);
    /// <summary>Session failures in a row now (0 again after an answered turn).</summary>
    public int SessionFailures { get { lock (_gate) return _failures; } }
    /// <summary>How long one session turn may take; then the wake goes as one plain call within what is left of its deadline.</summary>
    public TimeSpan TurnTimeout { get; init; } = TimeSpan.FromSeconds(30);
    /// <summary>The respawn wait after the first session failure in a row; it doubles per failure up to <see cref="RespawnMax"/>.</summary>
    public TimeSpan RespawnBase { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan RespawnMax { get; init; } = TimeSpan.FromSeconds(30);

    public void Warm(string system)
    {
        List<ICoachPipe>? drop = null;
        lock (_gate)
        {
            if (_closing.IsCancellationRequested) _closing = new CancellationTokenSource();
            _closed = false;
            if (_system != system) drop = DropLocked();
            _system = system;
            _failures = 0;
            _retryAt = TimeSpan.Zero;
            _spare ??= StartSpare(system, TimeSpan.Zero);
        }
        if (drop is not null) Close(drop);
    }

    public async Task<CoachReply> CompleteAsync(string system, string user, CancellationToken ct)
    {
        var s = await TakeAsync(system).ConfigureAwait(false);
        if (s is null) return await FallbackAsync(system, user, ct).ConfigureAwait(false);
        Interlocked.Increment(ref _turns);
        // one wake, one deadline (ct, the coach's call limit): the session turn gets at most TurnTimeout of it
        using var turn = CancellationTokenSource.CreateLinkedTokenSource(ct);
        turn.CancelAfter(TurnTimeout);
        try
        {
            var reply = await TurnAsync(s, user, turn.Token).ConfigureAwait(false);
            s.Turns++;
            lock (_gate)
            {
                if (!_closed && _system == system)
                {
                    _failures = 0;
                    _retryAt = TimeSpan.Zero;
                    if (_live is null && s.Usable) { _live = s; s = null; }
                    _spare ??= StartSpare(system, TimeSpan.Zero);
                }
            }
            s?.Pipe.Dispose();
            return reply.InputTokens + reply.OutputTokens + reply.CacheReadTokens + reply.CacheWriteTokens > 0
                ? reply : CliRunner.Estimate(reply.Text, system, user);
        }
        catch (Exception ex)
        {
            if (turn.IsCancellationRequested) Close(s.Pipe); else s.Pipe.Dispose();
            bool closed;
            lock (_gate) closed = _closed;
            // ended on purpose (pause, Stop: the coach closes the provider before it cancels the call): not a failure
            if (closed && ct.IsCancellationRequested) throw new OperationCanceledException(ct);
            Interlocked.Increment(ref _failedCalls);
            Failed(system);
            if (ct.IsCancellationRequested)
            {
                // the wake's own deadline is spent: no plain call with a second deadline after it (a late cue is useless)
                Log.Warn("coach: the Claude Code session gave no answer within the wake's deadline; a new session is started");
                throw new OperationCanceledException(ct);
            }
            Log.Warn(turn.IsCancellationRequested
                ? $"coach: the Claude Code session gave no answer in {TurnTimeout.TotalSeconds:0} s; this wake goes as one plain call"
                : $"coach: the Claude Code session failed ({ex.GetType().Name}: {ex.Message}); this wake goes as one plain call");
            return await FallbackAsync(system, user, ct).ConfigureAwait(false);
        }
    }

    private async Task<CoachReply> FallbackAsync(string system, string user, CancellationToken ct)
    {
        Interlocked.Increment(ref _fallbacks);
        try
        {
            return await _once.CompleteAsync(system, user, ct).ConfigureAwait(false);
        }
        catch (Exception)
        {
            bool closed;
            lock (_gate) closed = _closed;
            if (!(closed && ct.IsCancellationRequested)) Interlocked.Increment(ref _failedCalls);
            throw;
        }
    }

    /// <summary>The respawn wait still to run (zero when no failure is backing off).</summary>
    private TimeSpan WaitLocked() => _retryAt > _clock.Elapsed ? _retryAt - _clock.Elapsed : TimeSpan.Zero;

    /// <summary>
    /// The live session if it is still usable, else the warm standby. Null (the wake goes as one plain call): closed,
    /// given up on sessions, never warmed for this prompt (the translator, a one-off call), or the standby died or never
    /// started (a session failure; no cold session start in the meeting).
    /// </summary>
    private async Task<Session?> TakeAsync(string system)
    {
        Session? live;
        Task<Session?>? spare = null;
        lock (_gate)
        {
            if (_closed || _system != system) return null;
            live = _live;
            _live = null;
            if (live is { Usable: true }) return live;
            _spare ??= StartSpare(system, WaitLocked());
            // in the respawn backoff wait: this wake goes as one plain call, the respawn keeps its time
            if (_spare.IsCompleted || WaitLocked() == TimeSpan.Zero)
            {
                spare = _spare;
                _spare = null;
            }
        }
        live?.Pipe.Dispose();
        if (spare is null) return null;
        var s = await spare.ConfigureAwait(false);
        if (s is { Pipe.Alive: true }) return s;
        s?.Pipe.Dispose();
        Log.Warn("coach: no Claude Code session was ready; this wake goes as one plain call");
        Failed(system);
        return null;
    }

    /// <summary>One more session failure in a row: a new session after the backoff wait (the kit's respawn), never a stop.</summary>
    private void Failed(string system)
    {
        TimeSpan wait;
        int failures;
        lock (_gate)
        {
            if (_closed || _system != system) return;
            failures = ++_failures;
            var ms = Math.Min(RespawnMax.TotalMilliseconds, RespawnBase.TotalMilliseconds * Math.Pow(2, Math.Min(30, failures - 1)));
            wait = TimeSpan.FromMilliseconds(ms);
            _retryAt = _clock.Elapsed + wait;
            _spare ??= StartSpare(system, wait);
        }
        Log.Warn($"coach: {failures} Claude Code session failure(s) in a row; a new session starts in {wait.TotalSeconds:0.#} s");
    }

    private static async Task<CoachReply> TurnAsync(Session s, string user, CancellationToken ct)
    {
        // a cancelled wake (pause, Stop, timeout) ends the session at once: its output would be out of step
        using var reg = ct.Register(() => Close(s.Pipe));
        var msg = JsonSerializer.Serialize(new
        {
            type = "user",
            message = new { role = "user", content = new[] { new { type = "text", text = user } } },
        });
        await s.Pipe.SendAsync(msg, ct).ConfigureAwait(false);
        var sb = new StringBuilder();
        while (true)
        {
            var line = await s.Pipe.ReadLineAsync(ct).ConfigureAwait(false)
                       ?? throw new IOException("the session ended before its answer");
            if (line.Trim().Length == 0) continue;
            sb.Append(line).Append('\n');
            if (IsResult(line)) break;
        }
        return ClaudeCliProvider.Parse(sb.ToString(), "", 0);
    }

    /// <summary>True for the stream-json event that ends a turn ({"type":"result",...}).</summary>
    public static bool IsResult(string line)
    {
        if (!line.TrimStart().StartsWith('{')) return false;
        try
        {
            using var d = JsonDocument.Parse(line);
            return d.RootElement.ValueKind == JsonValueKind.Object
                   && d.RootElement.TryGetProperty("type", out var t)
                   && t.ValueKind == JsonValueKind.String && t.GetString() == "result";
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>Starts a session on the thread pool, after <paramref name="wait"/> (the respawn backoff); closing ends the wait.</summary>
    private Task<Session?> StartSpare(string system, TimeSpan wait)
    {
        var closing = _closing.Token;
        return Task.Run<Session?>(async () =>
        {
            if (wait > TimeSpan.Zero)
            {
                try { await Task.Delay(wait, closing).ConfigureAwait(false); }
                catch (OperationCanceledException) { return null; }
            }
            lock (_gate)
            {
                if (_closed || _system != system) return null;
            }
            return Start(system);
        });
    }

    /// <summary>Ends sessions on the thread pool: a Claude Code tree kill never runs on the caller's (UI) thread or under the lock.</summary>
    private static void Close(ICoachPipe pipe) => _ = Task.Run(pipe.Dispose);

    private static void Close(List<ICoachPipe> pipes)
    {
        if (pipes.Count > 0) _ = Task.Run(() => { foreach (var p in pipes) p.Dispose(); });
    }

    private Session? Start(string system)
    {
        try
        {
            var pipe = _start(system);
            Interlocked.Increment(ref _started);
            return new Session(pipe);
        }
        catch (Exception ex)
        {
            Log.Warn($"coach: a Claude Code session did not start ({ex.GetType().Name}: {ex.Message})");
            return null;
        }
    }

    /// <summary>Takes both sessions out; the caller ends the returned pipes with <see cref="Close(List{ICoachPipe})"/> after the lock.</summary>
    private List<ICoachPipe> DropLocked()
    {
        var drop = new List<ICoachPipe>();
        if (_live is { } l) drop.Add(l.Pipe);
        _live = null;
        if (_spare is { } t)
        {
            _spare = null;
            _ = t.ContinueWith(x => { if (x.IsCompletedSuccessfully) x.Result?.Pipe.Dispose(); }, TaskScheduler.Default);
        }
        return drop;
    }

    /// <summary>The recording ended: both sessions are closed. A later <see cref="Warm"/> starts them again.</summary>
    public void Dispose()
    {
        List<ICoachPipe> drop;
        CancellationTokenSource closing;
        lock (_gate)
        {
            _closed = true;
            closing = _closing;
            drop = DropLocked();
        }
        // out of the lock and off the caller's thread (pause runs on the UI thread): cancel the respawn waits, kill the trees
        closing.Cancel();
        Close(drop);
    }
}

/// <summary>A Claude Code process in stream-json mode: one JSON user message per line in, events per line out.</summary>
public sealed class ClaudeProcessPipe : ICoachPipe
{
    private readonly Process _p;
    private readonly string _temp;
    private int _done;

    /// <summary>The Claude Code process id (tests: it is in RecBox's job and its kill-at-exit list).</summary>
    public int ProcessId => _p.Id;

    private ClaudeProcessPipe(Process p, string temp)
    {
        _p = p;
        _temp = temp;
    }

    /// <summary>The one-call flags (no tools, no settings, no MCP, no session saved) with stream-json in and out.</summary>
    public static IReadOnlyList<string> Arguments(string model, string systemFile)
    {
        var a = ClaudeCliProvider.Arguments(model, systemFile).ToList();
        var i = a.IndexOf("--output-format");
        if (i >= 0 && i + 1 < a.Count) a[i + 1] = "stream-json";
        a.InsertRange(1, new[] { "--input-format", "stream-json", "--verbose" });
        return a;
    }

    public static ClaudeProcessPipe Start(string exe, string model, string system)
    {
        var file = CliRunner.NewTempFile(system);
        try
        {
            var psi = CliRunner.StartInfo(exe, Arguments(model, file));
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardInput = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            psi.StandardInputEncoding = new UTF8Encoding(false);
            psi.StandardOutputEncoding = new UTF8Encoding(false);
            psi.StandardErrorEncoding = new UTF8Encoding(false);
            var p = new Process { StartInfo = psi };
            if (!p.Start())
            {
                p.Dispose();
                throw new IOException("Claude Code did not start");
            }
            // in RecBox's job for AI tools (dies with RecBox, also when it is killed) and killed at exit like a call
            CliRunner.Adopt(p);
            p.ErrorDataReceived += (_, _) => { };
            p.BeginErrorReadLine();
            return new ClaudeProcessPipe(p, file);
        }
        catch
        {
            CliRunner.DeleteTemp(file);
            throw;
        }
    }

    public bool Alive
    {
        get
        {
            if (Volatile.Read(ref _done) != 0) return false;
            try { return !_p.HasExited; }
            catch (InvalidOperationException) { return false; }
        }
    }

    public async Task SendAsync(string line, CancellationToken ct)
    {
        await _p.StandardInput.WriteLineAsync(line.AsMemory(), ct).ConfigureAwait(false);
        await _p.StandardInput.FlushAsync(ct).ConfigureAwait(false);
    }

    public async Task<string?> ReadLineAsync(CancellationToken ct) =>
        await _p.StandardOutput.ReadLineAsync(ct).ConfigureAwait(false);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _done, 1) != 0) return;
        try { if (!_p.HasExited) _p.Kill(entireProcessTree: true); }
        catch (Exception) { } // already gone
        CliRunner.Release(_p);
        _p.Dispose();
        CliRunner.DeleteTemp(_temp);
    }
}

/// <summary>One answered wake: when the speech that woke it ended, when the call started, how long the call took.</summary>
public sealed record CoachWakeTiming(double SpeechEnd, double Started, double CallSeconds, int Cues)
{
    /// <summary>Seconds from the end of the wake's last speech to its applied answer (wait for the wake plus the call).</summary>
    public double Delay => Math.Max(0, Started - SpeechEnd) + CallSeconds;
}

/// <summary>The coach replay's numbers: wakes, model calls, cue delay p50 / p95, tokens.</summary>
public static class CoachDelays
{
    /// <summary>Nearest-rank percentile (p 0..1) of the values; 0 for none.</summary>
    public static double Percentile(IReadOnlyList<double> values, double p)
    {
        if (values.Count == 0) return 0;
        var v = values.OrderBy(x => x).ToList();
        var i = (int)Math.Ceiling(p * v.Count) - 1;
        return v[Math.Clamp(i, 0, v.Count - 1)];
    }

    /// <param name="calls">Real model calls (session turns plus plain calls, answered or failed).</param>
    /// <param name="failed">Model calls that failed.</param>
    /// <param name="fallbacks">Wakes answered by a plain call because no session could answer.</param>
    public static string Report(int wakes, long calls, int failed, int fallbacks, string usage, IReadOnlyList<CoachWakeTiming> timings)
    {
        var cue = timings.Where(t => t.Cues > 0).Select(t => t.Delay).ToList();
        var all = timings.Select(t => t.Delay).ToList();
        return string.Create(CultureInfo.InvariantCulture,
            $"coach replay: {wakes} wake(s), {calls} model call(s) ({failed} failed, {fallbacks} plain fallback(s)); cue delay (speech end to cue) {Spread(cue)} over {cue.Count} cue(s); " +
            $"answer delay (speech end to answer) {Spread(all)} over {all.Count} answer(s); cost: tokens {usage} (no prices)");
    }

    private static string Spread(IReadOnlyList<double> v) => v.Count == 0
        ? "none"
        : string.Create(CultureInfo.InvariantCulture, $"p50 {Percentile(v, 0.5):0.0} s, p95 {Percentile(v, 0.95):0.0} s");
}
