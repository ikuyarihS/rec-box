using System.Diagnostics;
using System.Globalization;
using NAudio.Wave;
using RecBox.Core.Settings;
using Whisper.net.LibraryLoader;

namespace RecBox.Core.Transcription;

public enum GpuTestResult
{
    Works,
    Failed,
    /// <summary>Nothing learned (no model on disk, too little memory, RecBox closed meanwhile): asked again at the next start.</summary>
    NotTested,
}

/// <param name="Reason">Why it failed or was not tested.</param>
/// <param name="Model">The model it ran.</param>
/// <param name="Speed">Seconds of audio per second of work, model load included.</param>
public sealed record GpuTest(GpuTestResult Result, string? Reason = null, string? Model = null, double Speed = 0);

/// <summary>
/// Whether transcription uses the graphics card after it failed. A failure turns the card off for this run of RecBox
/// only: the reason and the time are kept, and at the next start the card decodes a short clip and is used again when
/// that works. It stays off only after <see cref="MaxFailures"/> real failures within <see cref="FailureWindow"/>.
/// A switch set by hand (no GpuDisabledReason) is never touched.
/// </summary>
public static class GpuCard
{
    public const int MaxFailures = 3;
    /// <summary>Older failures no longer count. A test that works does not clear them: a card that passes the clip and then fails in every meeting still ends up off.</summary>
    public static readonly TimeSpan FailureWindow = TimeSpan.FromDays(14);
    public const double ClipSeconds = 6;
    /// <summary>A card that hangs is a failed one. The clip takes seconds; loading the model from a slow disk may take a minute.</summary>
    public static readonly TimeSpan TestTimeout = TimeSpan.FromMinutes(3);

    /// <summary>RecBox turns the card off by itself.</summary>
    /// <param name="failure">False: the card works but was slower than the processor, which is not counted as a failure.</param>
    public static void TurnOff(AppSettings s, string reason, DateTime utcNow, bool failure = true)
    {
        s.UseGpu = false;
        s.GpuDisabledReason = reason;
        s.GpuDisabledAt = utcNow;
        s.GpuFailures = Recent(s, utcNow);
        if (failure) s.GpuFailures.Add(utcNow);
    }

    /// <summary>The switch in Settings or the button on the main screen: the user's choice, with a clean slate.</summary>
    public static void SetByHand(AppSettings s, bool on)
    {
        s.UseGpu = on;
        s.GpuDisabledReason = null;
        s.GpuDisabledAt = null;
        s.GpuFailures = new List<DateTime>();
    }

    public static bool TurnedOffByRecBox(AppSettings s) => !s.UseGpu && !string.IsNullOrWhiteSpace(s.GpuDisabledReason);

    private static List<DateTime> Recent(AppSettings s, DateTime utcNow) =>
        (s.GpuFailures ?? new List<DateTime>()).Where(t => (utcNow - t).Duration() <= FailureWindow).ToList();

    /// <summary>The card failed again and again: RecBox stays on the processor and does not test it at start.</summary>
    public static bool StaysOff(AppSettings s, DateTime utcNow) => TurnedOffByRecBox(s) && Recent(s, utcNow).Count >= MaxFailures;

    /// <summary>At start: RecBox turned the card off (also a version that kept no time) and it has not failed too often.</summary>
    public static bool ShouldTest(AppSettings s, DateTime utcNow) => TurnedOffByRecBox(s) && !StaysOff(s, utcNow);

    /// <summary>The line under the switch in Settings: when and why RecBox turned the card off and what happens next; null when it did not.</summary>
    public static string? Note(AppSettings s, DateTime utcNow)
    {
        if (!TurnedOffByRecBox(s)) return null;
        var why = s.GpuDisabledAt is { } at
            ? Loc.F("gpu_turned_off_at", at.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture), s.GpuDisabledReason)
            : Loc.F("gpu_turned_off", s.GpuDisabledReason);
        return why + Environment.NewLine + (StaysOff(s, utcNow) ? Loc.F("gpu_stays_off", Recent(s, utcNow).Count) : Loc.T("gpu_tested_at_start"));
    }

    /// <summary>
    /// The graphics card live text could run on while it is turned off, or null: the card is on, there is none that fits,
    /// or it was turned off because it was slower than the processor.
    /// </summary>
    public static string? IdleCard(AppSettings s, HardwareProfile hw, string? language)
    {
        if (s.UseGpu) return null;
        var pick = ModelPicker.Pick(hw, TranscriptionUse.Live, gpuAllowed: true, language);
        if (!pick.Gpu || pick.Refusal is not null) return null;
        return OffForSpeed(s, pick.Model.Key) ? null : hw.Gpu?.Name;
    }

    private static bool OffForSpeed(AppSettings s, string model) =>
        TurnedOffByRecBox(s)
        && !(s.GpuDisabledAt is { } at && s.GpuFailures?.Contains(at) == true)
        && s.Speeds.TryGetValue($"gpu:{model}", out var gpu) && s.Speeds.TryGetValue($"cpu:{model}", out var cpu) && gpu < cpu;

    private const string TestFolder = "recbox-gpu-test-";

    /// <summary>The made-up clip of a test that RecBox closed on. One that is still in use stays.</summary>
    public static void ClearOldTests()
    {
        try
        {
            foreach (var old in Directory.GetDirectories(Path.GetTempPath(), TestFolder + "*"))
                if (DateTime.UtcNow - Directory.GetCreationTimeUtc(old) > TimeSpan.FromMinutes(10))
                    try { Directory.Delete(old, true); } catch { }
        }
        catch (Exception ex) { Log.Info($"old graphics card tests not cleared: {ex.Message}"); }
    }

    /// <summary>
    /// Decodes a short clip on the graphics card in the same worker process as a transcript, so a crash ends only that
    /// process. Never throws.
    /// </summary>
    public static async Task<GpuTest> TestAsync(AppSettings settings, HardwareProfile hw, WorkerRunner? runner = null, CancellationToken ct = default, TimeSpan? timeout = null)
    {
        ClearOldTests();
        var dir = Path.Combine(Path.GetTempPath(), $"{TestFolder}{Guid.NewGuid():N}");
        try
        {
            var s = settings.Clone();
            s.UseGpu = true;
            ModelChoice Plan(string model, TranscriptionUse use)
            {
                s.WhisperModel = model;
                return ModelPicker.Plan(s, hw, use);
            }
            // the transcript's model, else live text's (always Auto, whatever is chosen for the transcript), else any on disk:
            // a model that is not downloaded never keeps the card off
            var choice = new[] { (settings.WhisperModel, TranscriptionUse.File), (WhisperModels.AutoKey, TranscriptionUse.Live) }
                .Concat(WhisperModels.All.Select(m => (m.Key, TranscriptionUse.Live)))
                .Select(x => Plan(x.Item1, x.Item2))
                .FirstOrDefault(c => c.Gpu && c.Model.IsPresent && c.Refusal is null);
            if (choice is null) return new GpuTest(GpuTestResult.NotTested, "no graphics card, model or memory for a test");
            var model = choice.Model;

            Directory.CreateDirectory(dir);
            var clip = Path.Combine(dir, "clip.wav");
            WriteClip(clip);
            Log.Info($"graphics card test: {ClipSeconds:0} s clip with {model.Key} (turned off: {settings.GpuDisabledReason})");
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(timeout ?? TestTimeout);
            var sw = Stopwatch.StartNew();
            WorkerOutcome o;
            try
            {
                o = await (runner ?? WorkerRunner.Default).RunAsync(
                    new WorkerRequest(model.Path, new[] { clip }, Path.Combine(dir, "result.json"), true, "en", false, choice.Threads), null, limit.Token);
            }
            catch (OperationCanceledException)
            {
                return ct.IsCancellationRequested || WorkerStop.Ending
                    ? new GpuTest(GpuTestResult.NotTested, "stopped")
                    : new GpuTest(GpuTestResult.Failed, Loc.T("gpu_test_no_answer"), model.Key);
            }
            if (o.Ok)
                return o.Result!.Runtime == nameof(RuntimeLibrary.Vulkan)
                    ? new GpuTest(GpuTestResult.Works, null, model.Key, ClipSeconds / Math.Max(0.001, sw.Elapsed.TotalSeconds))
                    : new GpuTest(GpuTestResult.Failed, Loc.F("gpu_tx_unavailable", o.Result.Runtime ?? "?"), model.Key);
            // interrupted, no memory, or a worker that never started (-1): nothing learned about the card
            return o.Interrupted || o.ExitCode == WorkerExit.NoMemory || WorkerStop.NeverStarted(o.ExitCode)
                ? new GpuTest(GpuTestResult.NotTested, o.Reason, model.Key)
                : new GpuTest(GpuTestResult.Failed, Loc.F("gpu_tx_failed", o.Reason), model.Key);
        }
        catch (Exception ex)
        {
            Log.Error("graphics card test could not run", ex);
            return new GpuTest(GpuTestResult.NotTested, ex.Message);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    /// <summary>
    /// Takes a test's result into the settings; true when the card is used again. A card that was turned off for being
    /// slower than the processor also has to beat the processor's measured speed in the test.
    /// </summary>
    public static bool Apply(AppSettings s, GpuTest test, DateTime utcNow)
    {
        if (!TurnedOffByRecBox(s)) return s.UseGpu;
        Log.Info(string.Create(CultureInfo.InvariantCulture, $"graphics card test: {test.Result}, {test.Model ?? "no model"}, {test.Speed:0.0}x real time{(test.Reason is null ? "" : $" ({test.Reason})")}"));
        if (test.Result == GpuTestResult.Failed) TurnOff(s, test.Reason ?? Loc.T("tx_gpu_failed_short"), utcNow);
        if (test.Result != GpuTestResult.Works) return false;
        if (test.Model is { } model && OffForSpeed(s, model))
        {
            if (test.Speed <= s.Speeds[$"cpu:{model}"]) return false;
            s.Speeds[$"gpu:{model}"] = Math.Round(test.Speed, 2);
        }
        s.UseGpu = true;
        s.GpuDisabledReason = null;
        s.GpuDisabledAt = null;
        return true;
    }

    /// <summary>A made-up voice (a buzz with speech-like syllables and pauses), so the model really encodes and decodes; no recording is shipped.</summary>
    private static void WriteClip(string path)
    {
        const int rate = KitSegmenter.Rate;
        using var w = new WaveFileWriter(path, new WaveFormat(rate, 16, 1));
        for (var i = 0; i < (int)(ClipSeconds * rate); i++)
        {
            var t = i / (double)rate;
            var voiced = t % 3 is > 0.5 and < 2.5;
            double v = 0;
            if (voiced)
                for (var h = 1; h <= 20; h++) v += Math.Sin(2 * Math.PI * 140 * h * t) / h * (h is >= 4 and <= 6 or >= 10 and <= 12 ? 2 : 1);
            w.WriteSample((float)(0.1 * v * (0.55 + 0.45 * Math.Sin(2 * Math.PI * 4 * t))));
        }
    }
}
