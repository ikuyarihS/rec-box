using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using NAudio.Wave;
using RecBox.Core;
using RecBox.Core.Coaching;
using RecBox.Core.Session;
using RecBox.Core.Settings;
using RecBox.Core.Transcription;

namespace RecBox;

/// <summary>
/// Headless proof run (no window, no UI, no audio device): plays a saved recording's mic_16k.wav and
/// speaker_16k.wav into live text at recording pace, exactly as the capture taps would, then runs the transcript
/// after Stop, the same code paths the app uses. Writes live-transcript.txt/.json, transcript.md/.srt and
/// replay.json (model, device, lag) into the folder. Run it on a COPY of a recording.
/// Usage: RecBox.exe --replay &lt;copy dir&gt; [--profile pc|cpu] [--speed 1] [--language auto|vi|vi,ja] [--no-post] [--post-only]
/// --language: the checked spoken languages, as the main screen saves them (two or more = mixed mode).
/// --profile cpu: the hardware Auto sees on a low-end laptop (4 cores, 8 GB, no usable graphics card).
/// </summary>
public static class Replay
{
    public static bool IsCall(string[] args) => args.Length > 0 && args[0] == "--replay";

    private static StreamWriter? _out;

    private static void Say(string line)
    {
        var text = $"{DateTime.Now:HH:mm:ss} {line}";
        try { _out?.WriteLine(text); _out?.Flush(); } catch { }
        Log.Info($"replay: {line}");
    }

    public static int Run(string[] args)
    {
        if (args.Length < 2) return 2;
        var dir = Path.GetFullPath(args[1]);
        string Opt(string name, string def)
        {
            var i = Array.IndexOf(args, name);
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : def;
        }
        var profile = Opt("--profile", "pc");
        var speed = double.Parse(Opt("--speed", "1"), CultureInfo.InvariantCulture);
        var post = !args.Contains("--no-post");
        var liveOn = !args.Contains("--post-only");
        _out = new StreamWriter(Path.Combine(dir, $"replay-{profile}.log"), append: true, new UTF8Encoding(false));
        try
        {
            return RunAsync(dir, profile, speed, liveOn, post, Opt("--language", Languages.Auto)).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            Say($"FAILED: {ex}");
            return 1;
        }
        finally
        {
            _out.Dispose();
        }
    }

    /// <summary>
    /// kind_16k.wav of the replay copy. A 1.3.8 recording whose transcript is done no longer has it (Keep speech copies
    /// off): it is made from the Opus or FLAC track, as the transcript would.
    /// </summary>
    private static string SpeechInput(string dir, SessionManifest manifest, string kind)
    {
        var path = Path.Combine(dir, $"{kind}_16k.wav");
        if (File.Exists(path)) return path;
        var track = manifest.Sources.FirstOrDefault(s => s.Kind == kind) ?? throw new FileNotFoundException($"no {kind} track", path);
        Core.Audio.SessionFinalizer.WriteSpeechCopy(Path.Combine(dir, track.File), path);
        Say($"{kind}_16k.wav made from {track.File}");
        return path;
    }

    private static HardwareProfile Hardware(string profile)
    {
        var real = HardwareProbe.Measure();
        if (profile != "cpu") return real;
        const long gb = 1024L * 1024 * 1024;
        // a GTX 860M-era laptop seen without its graphics card: 4 cores, 8 GB, AVX2
        return new HardwareProfile(8 * gb, Math.Min(real.FreeRam > 0 ? real.FreeRam : 5 * gb, 5 * gb), 4, 8, real.Avx2, null, false);
    }

    private static async Task<int> RunAsync(string dir, string profile, double speed, bool liveOn, bool post, string spoken)
    {
        var manifest = SessionManifest.Load(dir) ?? throw new InvalidOperationException($"no session.json in {dir}");
        var hw = Hardware(profile);
        var settings = new AppSettings { WhisperModel = "auto", UseGpu = profile != "cpu", Language = spoken, TranscribeEnabled = true };
        Say($"replay of {manifest.Id} ({manifest.DurationSeconds:0} s), profile {profile}, speed {speed}x | {hw.Describe()}");
        var stats = new Dictionary<string, object?> { ["profile"] = profile, ["speed"] = speed, ["hardware"] = hw.Describe(), ["languageSetting"] = spoken };
        var language = settings.Language;
        // --post-only keeps the earlier live numbers of this folder and decodes in the language the live text locked
        var statsPath = Path.Combine(dir, $"replay-{profile}.json");
        if (!liveOn && File.Exists(statsPath))
        {
            using var old = JsonDocument.Parse(File.ReadAllText(statsPath));
            if (old.RootElement.TryGetProperty("live", out var oldLive))
            {
                stats["live"] = oldLive.Clone();
                if (oldLive.TryGetProperty("languageDetected", out var lang) && lang.ValueKind == JsonValueKind.String)
                    language = lang.GetString()!;
            }
        }
        // the app downloads the Auto pick before it runs; Plan alone would fall back to a smaller model on disk
        await EnsureAsync(ModelPicker.Pick(hw, TranscriptionUse.Live, settings.UseGpu, settings.Language).Model);
        if (post) await EnsureAsync(ModelPicker.Pick(hw, TranscriptionUse.File, settings.UseGpu, settings.Language).Model);

        if (liveOn)
        {
            var choice = ModelPicker.Plan(settings, hw, TranscriptionUse.Live);
            Say($"live choice: {choice.Reason}");
            await EnsureAsync(choice.Model);
            if (!SileroModel.IsPresent) await SileroModel.DownloadAsync(CancellationToken.None);

            var sw = new Stopwatch();
            Func<TimeSpan> clock = () => TimeSpan.FromTicks((long)(sw.Elapsed.Ticks * speed));
            // the kit-format rolling file of this replay (a copy folder: an earlier replay's file is replaced)
            var kitFile = Path.Combine(dir, KitTranscript.FileName);
            // r2 NOTE 7: a read-only kit file is removed too; one that cannot be removed is said, never a crash
            if (ReplayFiles.TryRemove(kitFile) is { } kept) Say($"earlier {KitTranscript.FileName} not removed: {kept}");
            stats["kitFile"] = KitTranscript.FileName;
            var live = new LiveTranscriber(new LiveTranscriberOptions
            {
                Choice = choice,
                Language = settings.Language,
                Vad = new VadService(SileroModel.Path),
                Clock = clock,
                KitFile = kitFile,
            });
            live.StatusChanged += s => Say($"live status: {s}");
            live.LanguageChanged += d => Say($"live language: {d}");
            var run = new LiveRun();
            run.Begin(live);
            live.Start();

            using var mic = new WaveFileReader(SpeechInput(dir, manifest, "mic"));
            using var spk = new WaveFileReader(SpeechInput(dir, manifest, "speaker"));
            var block = mic.WaveFormat.AverageBytesPerSecond / 10; // 100 ms, as the capture taps deliver
            var bufMic = new byte[block];
            var bufSpk = new byte[block];
            var gpuBusy = new GpuBusySampler();
            sw.Start();
            var lastReport = 0.0;
            for (var k = 1; ; k++)
            {
                var due = TimeSpan.FromSeconds(k * 0.1);
                var wait = (due - clock()).TotalMilliseconds / speed;
                if (wait > 1) await Task.Delay(TimeSpan.FromMilliseconds(wait));
                var nm = mic.Read(bufMic, 0, block);
                var ns = spk.Read(bufSpk, 0, block);
                if (nm <= 0 && ns <= 0) break;
                if (nm > 0) live.Feed(LiveSource.Mic, bufMic, nm, mic.WaveFormat);
                if (ns > 0) live.Feed(LiveSource.Speaker, bufSpk, ns, spk.WaveFormat);
                if (due.TotalSeconds - lastReport >= 60)
                {
                    lastReport = due.TotalSeconds;
                    Say($"at {due.TotalSeconds:0} s: {live.Lines.Count} line(s), lag {live.LagSeconds:0.0} s");
                }
            }
            var fed = clock().TotalSeconds;
            // the app's Stop: 3 s grace for the last chunks
            var result = await run.End(TimeSpan.FromSeconds(3))!;
            var gpu = gpuBusy.Stop();
            object msPerAudioSecond = live.DecodedSeconds > 0 ? Math.Round(live.DecodeMs / live.DecodedSeconds, 1) : GpuBusySampler.Unmeasured;
            Say($"gpu busy (nvidia-smi utilization.gpu, every 1 s): avg {gpu.Avg} %, p95 {gpu.P95} %, {gpu.Samples} sample(s); decode {msPerAudioSecond} ms per audio second");
            LiveTranscriptStore.Save(dir, manifest.Id, result, false);
            language = result.LanguageEffective;

            var lags = result.Lines.Where(l => !l.IsNote && l.Emitted is not null)
                .Select(l => (l.Emitted!.Value - l.End).TotalSeconds).OrderBy(x => x).ToArray();
            double Pct(double p) => lags.Length == 0 ? 0 : Math.Round(lags[Math.Min(lags.Length - 1, (int)(p * lags.Length))], 1);
            stats["live"] = new Dictionary<string, object?>
            {
                ["model"] = result.ModelKey,
                ["runtime"] = result.Runtime,
                ["device"] = result.Device,
                ["choice"] = choice.Reason,
                ["languageDetected"] = result.LanguageDetected,
                ["lines"] = result.Lines.Count(l => !l.IsNote),
                ["notes"] = result.Lines.Where(l => l.IsNote).Select(l => l.Text).ToArray(),
                ["echoTagged"] = result.Lines.Count(l => l.Echo),
                ["mergedChunks"] = result.MergedChunks,
                ["skippedSeconds"] = Math.Round(result.SkippedSeconds, 1),
                ["restarts"] = result.Restarts,
                ["maxLag"] = Math.Round(result.MaxLagSeconds, 1),
                ["lagP50"] = Pct(0.5),
                ["lagP95"] = Pct(0.95),
                ["lagMaxLine"] = lags.Length == 0 ? 0 : Math.Round(lags[^1], 1),
                ["fedSeconds"] = Math.Round(fed, 1),
                ["gpuBusyAvg"] = gpu.Avg,
                ["gpuBusyP95"] = gpu.P95,
                ["gpuBusySamples"] = gpu.Samples,
                ["decodeMsPerAudioSecond"] = msPerAudioSecond,
            };
            Say($"live done: {JsonSerializer.Serialize(stats["live"])}");
        }

        if (post)
        {
            var info = await TranscriptionService.TranscribeSessionAsync(dir, manifest, settings,
                new Progress<string>(p => Say($"transcript: {p}")), CancellationToken.None, hardware: hw,
                language: Languages.IsAuto(language) ? null : language);
            stats["transcript"] = new Dictionary<string, object?>
            {
                ["status"] = info.Status,
                ["model"] = info.Model,
                ["runtime"] = info.Runtime,
                ["device"] = info.Device,
                ["language"] = info.Language,
                ["seconds"] = info.Seconds,
                ["error"] = info.Error,
            };
            Say($"transcript done: {JsonSerializer.Serialize(stats["transcript"])}");
        }

        File.WriteAllText(Path.Combine(dir, $"replay-{profile}.json"), JsonSerializer.Serialize(stats, new JsonSerializerOptions { WriteIndented = true }));
        return 0;
    }

    private static async Task EnsureAsync(WhisperModelInfo model)
    {
        if (model.IsPresent) return;
        Say($"downloading {model.Name} (once)");
        await TranscriptionService.DownloadAsync(model, null, CancellationToken.None);
    }
}

/// <summary>
/// GPU busy during a replay: nvidia-smi --query-gpu=utilization.gpu once a second, hidden, killed after 3 s when slow.
/// No nvidia-smi (or not one reading): "unmeasured", never 0.
/// </summary>
internal sealed class GpuBusySampler
{
    public const string Unmeasured = "unmeasured";
    private readonly List<int> _samples = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;
    private bool _missing;

    public GpuBusySampler() => _loop = Task.Run(LoopAsync);

    private async Task LoopAsync()
    {
        while (!_cts.IsCancellationRequested && !_missing)
        {
            var next = Task.Delay(1000, _cts.Token);
            if (Sample() is { } v) lock (_samples) _samples.Add(v);
            try { await next; } catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>One reading (the busiest NVIDIA card, percent), or null: no nvidia-smi, slower than 3 s, or unreadable.</summary>
    private int? Sample()
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo("nvidia-smi.exe", "--query-gpu=utilization.gpu --format=csv,noheader,nounits")
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            });
            if (p is null) { _missing = true; return null; }
            var read = p.StandardOutput.ReadToEndAsync();
            _ = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(3000))
            {
                try { p.Kill(true); } catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                return null;
            }
            return read.Wait(1000) ? Parse(read.Result) : null;
        }
        catch (System.ComponentModel.Win32Exception) { _missing = true; return null; }
        catch (Exception ex) when (ex is InvalidOperationException or IOException) { return null; }
    }

    /// <summary>The highest percent in nvidia-smi's lines ("37" per card), null when none parses.</summary>
    internal static int? Parse(string output)
    {
        int? best = null;
        foreach (var line in output.Split('\n'))
            if (int.TryParse(line.Trim().TrimEnd('%').Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) && v is >= 0 and <= 100)
                best = Math.Max(best ?? 0, v);
        return best;
    }

    /// <summary>Stops sampling: the average and the 95th percentile in percent, or "unmeasured" with no reading.</summary>
    public (object Avg, object P95, int Samples) Stop()
    {
        _cts.Cancel();
        try { _loop.Wait(TimeSpan.FromSeconds(4)); } catch (AggregateException) { }
        int[] s;
        lock (_samples) s = _samples.OrderBy(x => x).ToArray();
        if (s.Length == 0) return (Unmeasured, Unmeasured, 0);
        return (Math.Round(s.Average(), 1), s[Math.Min(s.Length - 1, (int)(0.95 * s.Length))], s.Length);
    }
}

/// <summary>
/// Headless tools, no window:
/// RecBox.exe --coach-replay &lt;recording folder or live-transcript.json&gt; --out &lt;folder&gt; [--brief &lt;file&gt;] [--goal &lt;text&gt;]
///   [--style &lt;key&gt;] [--provider fake|claude|codex|gemini|openai] [--model &lt;id&gt;] [--minutes &lt;n&gt;] [--max-calls &lt;n&gt;] [--languages vi,en]
///   runs the recording's live text through the live coach (fake = rule-based, nothing leaves the PC; the default).
/// RecBox.exe --repair-wav &lt;file or folder&gt;: fixes the headers of WAV files a crash left unfinished (the kit's repair_header).
/// </summary>
public static class Tools
{
    public static bool IsCall(string[] args) => args.Length > 0 && args[0] is "--coach-replay" or "--repair-wav";

    public static int Run(string[] args)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine($"{args[0]}: give a file or folder");
            return 2;
        }
        string Opt(string name, string def)
        {
            var i = Array.IndexOf(args, name);
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : def;
        }
        try
        {
            if (args[0] == "--repair-wav")
            {
                var fixedFiles = WavRepair.FixAll(Path.GetFullPath(args[1]));
                foreach (var f in fixedFiles) Console.WriteLine($"fixed {f}");
                Console.WriteLine($"{fixedFiles.Count} file(s) fixed");
                return 0;
            }
            var input = Path.GetFullPath(args[1]);
            var json = Directory.Exists(input) ? Path.Combine(input, LiveTranscriptStore.JsonFile) : input;
            var outDir = Path.GetFullPath(Opt("--out", Path.Combine(Path.GetDirectoryName(json)!, "coach-replay")));
            Directory.CreateDirectory(outDir);
            using var log = new StreamWriter(Path.Combine(outDir, "coach-replay.log"), append: true, new UTF8Encoding(false));
            void Say(string line)
            {
                var text = $"{DateTime.Now:HH:mm:ss} {line}";
                Console.WriteLine(text);
                log.WriteLine(text);
                log.Flush();
                Log.Info($"coach replay: {line}");
            }
            var settings = new CoachSettings
            {
                Enabled = true,
                Goal = Opt("--goal", ""),
                Brief = Opt("--brief", "") is { Length: > 0 } b ? File.ReadAllText(b) : "",
                Style = Opt("--style", "balanced"),
                Model = Opt("--model", CoachModels.Default),
                CodexModel = Opt("--model", ""),
                GeminiModel = Opt("--model", ""),
                MaxWakes = int.Parse(Opt("--max-calls", "300"), CultureInfo.InvariantCulture),
            };
            var kind = Opt("--provider", "fake");
            settings.Provider = kind switch
            {
                "claude" => CoachProviderKind.ClaudeCli,
                "codex" => CoachProviderKind.CodexCli,
                "gemini" => CoachProviderKind.GeminiCli,
                "openai" => CoachProviderKind.OpenAiCompatible,
                _ => CoachProviderKind.Fake,
            };
            if (settings.Provider == CoachProviderKind.OpenAiCompatible)
            {
                settings.Endpoint = Opt("--endpoint", settings.Endpoint);
                settings.EndpointModel = Opt("--model", settings.EndpointModel);
            }
            var provider = CoachProviders.Create(settings);
            var lines = CoachReplay.Lines(json);
            Say($"replay of {json}: {lines.Count} live line(s), coach {provider.Name} / {provider.Model}, sends out: {!provider.IsLocal}");
            var minutes = double.Parse(Opt("--minutes", "0"), CultureInfo.InvariantCulture);
            var id = Path.GetFileName(Path.GetDirectoryName(json)) ?? "replay";
            var langs = Opt("--languages", "") is { Length: > 0 } given ? given.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries) : CoachReplay.Languages(json);
            Say($"languages for the junk filter: {string.Join(", ", langs)}");
            var snap = CoachReplay.RunAsync(lines, settings, provider, outDir, id, minutes, Say, langs).GetAwaiter().GetResult();
            Say($"usage: {snap.UsageText}");
            Say($"wrote {Path.Combine(outDir, CoachStore.MarkdownFile)} and {CoachStore.JsonFile}");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"FAILED: {ex.Message}");
            Log.Error($"{args[0]} failed", ex);
            return 1;
        }
    }
}
