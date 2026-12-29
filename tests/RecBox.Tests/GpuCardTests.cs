using System.Diagnostics;
using RecBox.Core;
using RecBox.Core.Session;
using RecBox.Core.Settings;
using RecBox.Core.Transcription;
using Xunit;

namespace RecBox.Tests;

/// <summary>
/// A worker ended from outside (a Windows restart, RecBox closing) is interrupted, never a graphics card failure; a real
/// card failure falls back to the processor and the card is tested again at the next start. No real card is used: the
/// worker is cmd.exe or a small PowerShell stand-in.
/// </summary>
[Collection("serial")]
public sealed class GpuCardTests : IDisposable
{
    private const int EndedByWindows = 0x40010004;
    private const int StartedInShutdown = unchecked((int)0xC000026B);
    private const int AccessViolation = unchecked((int)0xC0000005);
    private const long Gb = 1024L * 1024 * 1024;
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(60);
    private static readonly DateTime Now = new(2026, 1, 10, 9, 30, 0, DateTimeKind.Utc);
    private static readonly HardwareProfile Card = new(32 * Gb, 20 * Gb, 8, 16, true, new GpuAdapter("NVIDIA GeForce RTX 3060", 0x10DE, 12 * Gb, 4 * Gb, false), true);
    private static readonly HardwareProfile NoCard = Card with { Gpu = null };

    private readonly string _home = Path.Combine(Path.GetTempPath(), "recbox-tests", "home-" + Guid.NewGuid().ToString("N"));
    private readonly string? _oldHome = Environment.GetEnvironmentVariable("RECBOX_HOME");
    private readonly Func<bool> _windowsEnding = WorkerStop.WindowsEnding;

    public GpuCardTests()
    {
        Directory.CreateDirectory(_home);
        Environment.SetEnvironmentVariable("RECBOX_HOME", _home);
        Directory.CreateDirectory(AppPaths.ModelsDir);
        File.WriteAllBytes(WhisperModels.Get("base").Path, new byte[4096]);
        WorkerStop.WindowsEnding = () => false;
    }

    public void Dispose()
    {
        WorkerStop.AppClosing(false);
        WorkerStop.WindowsEnding = _windowsEnding;
        Environment.SetEnvironmentVariable("RECBOX_HOME", _oldHome);
        try { Directory.Delete(_home, true); } catch { }
    }

    private static ProcessStartInfo Exit(int code) => new("cmd.exe", $"/c exit {code}");

    private static ProcessStartInfo Succeed(WorkerRequest r, string? runtime = null) =>
        new("cmd.exe", "/c echo {\"ok\":true,\"runtime\":\"" + (runtime ?? (r.Gpu ? "Vulkan" : "Cpu")) + "\",\"tracks\":[[{\"start\":1,\"end\":3,\"text\":\" speech of " +
                       Path.GetFileName(r.Inputs[0]).Split('.')[0] + " here\"}]]}> \"" + r.Output + "\"");

    private AppSettings Settings() => new() { OutputFolder = _home, TranscribeEnabled = true, WhisperModel = "base" };

    private string Session(string id, double seconds = 0)
    {
        var dir = Path.Combine(_home, "sessions", id);
        Directory.CreateDirectory(dir);
        var wav = Path.Combine(dir, "mic_16k.wav");
        if (seconds <= 0) File.WriteAllBytes(wav, new byte[44]);
        else
            using (var w = new NAudio.Wave.WaveFileWriter(wav, new NAudio.Wave.WaveFormat(16000, 16, 1)))
                for (var i = 0; i < (int)(seconds * 16000); i++) w.WriteSample(0.1f * MathF.Sin(i * 0.2f));
        new SessionManifest
        {
            Id = id,
            Sources = { new SourceTrack { Kind = "mic", File = "mic.wav", SpeechFile = "mic_16k.wav" } },
            Transcript = new TranscriptInfo { Status = "pending" },
            DurationSeconds = 60,
        }.Save(dir);
        return dir;
    }

    private static Task<TranscriptInfo> Transcribe(string dir, AppSettings s, WorkerRunner runner, double? part = null) =>
        TranscriptionService.TranscribeSessionAsync(dir, SessionManifest.Load(dir)!, s, null, CancellationToken.None, runner, Card, partSeconds: part).WaitAsync(Wait);

    private bool ResumedAtStart(string dir) => TranscriptionService.InterruptedSessions(Path.Combine(_home, "sessions")).Contains(dir);

    // ================= 1: interrupted, not failed =================

    [Theory]
    [InlineData(EndedByWindows)]
    [InlineData(StartedInShutdown)]
    [InlineData(WorkerExit.ParentGone)]
    public async Task AWorkerEndedFromOutside_IsInterrupted_NoProcessorRetry_AndResumesAtTheNextStart(int code)
    {
        var dir = Session("outside");
        var launches = new List<bool>();
        var info = await Transcribe(dir, Settings(), new WorkerRunner { Launch = r => { launches.Add(r.Gpu); return Exit(code); } });

        Assert.Equal(new[] { true }, launches);
        Assert.Equal("interrupted", info.Status);
        Assert.NotEqual(true, info.GpuFailed);
        Assert.Null(info.RuntimeNote);
        Assert.Equal(code, SessionManifest.Load(dir)!.Transcript.ExitCode);
        Assert.True(ResumedAtStart(dir));
    }

    [Fact]
    public async Task AWorkerThatNeverStarted_IsTriedOnTheProcessor_AndTheCardIsNotBlamed()
    {
        var dir = Session("never-started");
        var n = 0;
        var info = await Transcribe(dir, Settings(), new WorkerRunner { Launch = _ => { n++; return Exit(unchecked((int)0xC0000142)); } });
        Assert.Equal(2, n);
        Assert.NotEqual(true, info.GpuFailed);
        Assert.Equal("failed", info.Status);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WhileRecBoxOrWindowsCloses_ACrashCodeIsInterruptedToo(bool windows)
    {
        var dir = Session("closing");
        var n = 0;
        var info = await Transcribe(dir, Settings(), new WorkerRunner
        {
            Launch = _ =>
            {
                n++;
                if (windows) WorkerStop.WindowsEnding = () => true;
                else WorkerStop.AppClosing();
                return Exit(AccessViolation);
            },
        });
        Assert.Equal(1, n);
        Assert.Equal("interrupted", info.Status);
        Assert.NotEqual(true, info.GpuFailed);
    }

    [Fact]
    public async Task ARealCrash_ThenWindowsEndsTheRetry_KeepsBothFacts()
    {
        var dir = Session("both");
        var info = await Transcribe(dir, Settings(), new WorkerRunner { Launch = r => Exit(r.Gpu ? AccessViolation : EndedByWindows) });
        Assert.True(info.GpuFailed);
        Assert.Equal("interrupted", info.Status);
        Assert.True(ResumedAtStart(dir));
    }

    [Fact]
    public async Task ARestartInTheMiddleOfATranscript_ResumesFromTheLastPart_OnTheCard()
    {
        var dir = Session("middle", seconds: 25);
        var n = 0;
        var first = await Transcribe(dir, Settings(), new WorkerRunner { Launch = r => ++n == 2 ? Exit(EndedByWindows) : Succeed(r) }, part: 10);
        Assert.Equal("interrupted", first.Status);
        Assert.Equal(2, n);
        Assert.True(ResumedAtStart(dir));

        var requests = new List<WorkerRequest>();
        var second = await Transcribe(dir, Settings(), new WorkerRunner { Launch = r => { requests.Add(r); return Succeed(r); } }, part: 10);
        Assert.Equal("done", second.Status);
        Assert.Equal("Vulkan", second.Runtime);
        Assert.Equal(2, requests.Count); // parts 2 and 3; part 1 came from the checkpoint
        Assert.All(requests, r => Assert.True(r.Gpu));
        var md = File.ReadAllText(Path.Combine(dir, "transcript.md"));
        foreach (var piece in new[] { "part-0-0", "part-0-1", "part-0-2" }) Assert.Contains(piece, md);
        Assert.False(ResumedAtStart(dir));
    }

    [Fact]
    public void OldFailedTranscripts_ThatWindowsEnded_AreResumed_RealFailuresAreNot()
    {
        string Old(string id, string status, int? code)
        {
            var dir = Session(id);
            var m = SessionManifest.Load(dir)!;
            m.Transcript = new TranscriptInfo { Status = status, ExitCode = code };
            m.Save(dir);
            return dir;
        }
        Assert.True(ResumedAtStart(Old("ended", "failed", StartedInShutdown)));
        Assert.False(ResumedAtStart(Old("crashed", "failed", AccessViolation)));
        Assert.False(ResumedAtStart(Old("cancelled", "failed", null)));
        Assert.False(ResumedAtStart(Old("finished", "done", 0)));
    }

    [Theory]
    [InlineData("off")]
    [InlineData("failed")]
    [InlineData("model-missing")]
    [InlineData("done")]
    public async Task ClosingDuringTranscribeAgain_ResumesItAtTheNextStart_WhateverTheRecordingSaidBefore(string before)
    {
        string Recorded(string id)
        {
            var d = Session(id);
            var m = SessionManifest.Load(d)!;
            m.Transcript = new TranscriptInfo { Status = before, Language = "en" };
            m.Save(d);
            return d;
        }
        var (running, waiting, untouched) = (Recorded("running"), Recorded("waiting"), Recorded("untouched"));
        var queue = new TranscriptionQueue();
        var started = new TaskCompletionSource();
        var end = new TaskCompletionSource();
        var job = queue.Enqueue(running, async () =>
        {
            var runner = new WorkerRunner { Launch = r => { started.TrySetResult(); end.Task.Wait(Wait); return Succeed(r); } };
            await Task.Run(() => TranscriptionService.TranscribeSessionAsync(running, SessionManifest.Load(running)!, Settings(), null, CancellationToken.None, runner, Card, language: "vi"));
        });
        _ = queue.Enqueue(waiting, () => Task.CompletedTask);
        await started.Task.WaitAsync(Wait);
        foreach (var d in queue.Close().Append(untouched)) TranscriptionService.MarkInterrupted(d, "closed");
        Assert.True(ResumedAtStart(running));
        Assert.True(ResumedAtStart(waiting));
        Assert.False(ResumedAtStart(untouched)); // nothing was asked for: it stays as it was
        Assert.Equal("vi", SessionManifest.Load(running)!.Transcript.Language);

        // it still finished before the process ended: done, and a late mark (its translation still runs) does not undo that
        end.SetResult();
        await job.WaitAsync(Wait);
        Assert.False(TranscriptionService.MarkInterrupted(running, "closed"));
        Assert.Equal("done", SessionManifest.Load(running)!.Transcript.Status);
    }

    // ================= 1: live text =================

    private sealed class Worker(LiveWorkerConfig c, Func<LiveWorkerConfig, int?> start, Func<LiveWorkerConfig, int?> answer) : ILiveWorker
    {
        public string? Runtime { get; private set; }

        public Task StartAsync(TimeSpan timeout, CancellationToken ct)
        {
            if (start(c) is { } code) throw new LiveWorkerCrashedException("ended at start", code);
            Runtime = c.Gpu ? "Vulkan" : "Cpu";
            return Task.CompletedTask;
        }

        public Task<LiveReply> TranscribeAsync(LiveRequest r, TimeSpan timeout, CancellationToken ct) =>
            answer(c) is { } code ? throw new LiveWorkerCrashedException("ended", code)
                : Task.FromResult(new LiveReply { Id = r.Id, Ok = true, Segments = { new WorkerSegment { Start = 0.5, End = 1.5, Text = $" words number {r.Id} on {(c.Gpu ? "card" : "processor")}" } } });

        public void Dispose() { }
    }

    private LiveTranscriber Live(Func<LiveWorkerConfig, ILiveWorker> make, List<string> failures, bool gpu = true)
    {
        var live = new LiveTranscriber(new LiveTranscriberOptions
        {
            Choice = new ModelChoice(WhisperModels.Get("base"), gpu, 1, "test"),
            Clock = () => TimeSpan.FromSeconds(20),
            WorkerFactory = make,
            GpuEngines = () => Array.Empty<string>(),
            TempDir = Path.Combine(_home, "live-" + Guid.NewGuid().ToString("N")),
        });
        live.GpuFailed += r => { lock (failures) failures.Add(r); };
        return live;
    }

    private static SpeechChunk Chunk(double start) =>
        new(LiveSource.Speaker, TimeSpan.FromSeconds(start), TimeSpan.FromSeconds(start + 3), new float[3 * 16000]);

    private static async Task Until(Func<bool> done)
    {
        var sw = Stopwatch.StartNew();
        while (!done())
        {
            Assert.True(sw.Elapsed < Wait, "not in time");
            await Task.Delay(20);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LiveWorkerEndedFromOutside_StartsAgainOnTheCard_AndLosesNoSpeech(bool atStart)
    {
        var ends = 1;
        int? End() => Interlocked.Decrement(ref ends) >= 0 ? EndedByWindows : null;
        var configs = new List<LiveWorkerConfig>();
        var failures = new List<string>();
        var live = Live(c => { configs.Add(c); return new Worker(c, _ => atStart ? End() : null, _ => atStart ? null : End()); }, failures);
        live.Enqueue(Chunk(1));
        live.Start();
        await Until(() => live.Lines.Any(l => !l.IsNote));
        var lines = await live.StopAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(new[] { true, true }, configs.Select(c => c.Gpu));
        Assert.Empty(failures);
        Assert.True(live.OnGpu);
        Assert.Contains("on card", Assert.Single(lines).Text);
    }

    [Fact]
    public async Task LiveWorkerThatEndsWhileWindowsCloses_IsNotStartedAgain()
    {
        var starts = 0;
        var failures = new List<string>();
        var live = Live(c => { starts++; return new Worker(c, _ => null, _ => { WorkerStop.WindowsEnding = () => true; return AccessViolation; }); }, failures);
        live.Enqueue(Chunk(1));
        live.Start();
        await Until(() => live.Failed);
        var lines = await live.StopAsync(TimeSpan.Zero);
        Assert.Equal(1, starts);
        Assert.Empty(failures);
        Assert.True(Assert.Single(lines).IsNote); // the piece is noted as left for the full transcript
    }

    [Fact]
    public async Task FasterWhisperEndedFromOutside_IsNotCountedAgainstIt()
    {
        var ends = 1;
        var engines = new LiveEngines(() => new FasterWhisperPlan("python.exe", "fw-large-v3-turbo"),
            c => new Worker(c, _ => null, _ => null),
            (_, c) => new Worker(c, _ => null, _ => Interlocked.Decrement(ref ends) >= 0 ? EndedByWindows : null));
        var failures = new List<string>();
        var live = Live(engines.Create, failures);
        live.Enqueue(Chunk(1));
        live.Start();
        await Until(() => live.Lines.Any(l => !l.IsNote));
        await live.StopAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(0, engines.Failures);
        Assert.Empty(failures);
    }

    /// <summary>A real child process that says it is ready and then ends with a code, by itself or on the first request.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LiveWorkerProcess_GivesItsExitCode_AlsoWhenThePipeBreaksFirst(bool beforeTheRequest)
    {
        var script = "[Console]::Out.WriteLine('@ready {\"ok\":true,\"runtime\":\"Vulkan\"}'); [Console]::Out.Flush(); " +
                     (beforeTheRequest ? "" : "[void][Console]::In.ReadLine(); ") + $"[Environment]::Exit({EndedByWindows})";
        using var w = new ProcessLiveWorker(new LiveWorkerConfig("m", "base", true, "en", 1), _ => PowerShell(script));
        await w.StartAsync(Wait, CancellationToken.None);
        if (beforeTheRequest) await Task.Delay(300);
        var ex = await Assert.ThrowsAsync<LiveWorkerCrashedException>(() => w.TranscribeAsync(new LiveRequest { Id = 1 }, Wait, CancellationToken.None));
        Assert.Equal(EndedByWindows, ex.ExitCode);
    }

    [Fact]
    public async Task LiveWorkerProcess_WithoutMemory_IsNoCardFailure()
    {
        var failures = new List<string>();
        var script = "[Console]::Out.WriteLine('@ready {\"ok\":false,\"error\":\"not enough memory\"}'); [Console]::Out.Flush(); " + $"[Environment]::Exit({WorkerExit.NoMemory})";
        var live = Live(c => new ProcessLiveWorker(c, _ => PowerShell(script)), failures);
        live.Enqueue(Chunk(1));
        live.Start();
        await Until(() => live.Restarts > 0);
        await live.StopAsync(TimeSpan.Zero);
        Assert.Empty(failures);
        Assert.Contains("not enough memory", live.Status);
    }

    private static ProcessStartInfo PowerShell(string script)
    {
        var psi = new ProcessStartInfo("powershell.exe");
        foreach (var a in new[] { "-NoProfile", "-NonInteractive", "-EncodedCommand", Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(script)) })
            psi.ArgumentList.Add(a);
        return psi;
    }

    // ================= 2: a failure is not for good =================

    [Fact]
    public async Task ARealCardCrash_FallsBack_AndTheCardIsUsedAgainAfterTheTestAtTheNextStart()
    {
        var info = await Transcribe(Session("crash"), Settings(), new WorkerRunner { Launch = r => r.Gpu ? Exit(AccessViolation) : Succeed(r) });
        Assert.Equal("done", info.Status);
        Assert.True(info.GpuFailed);

        var s = Settings();
        GpuCard.TurnOff(s, info.RuntimeNote!, Now);
        SettingsStore.Save(s);

        s = SettingsStore.Load(); // the next start
        Assert.False(s.UseGpu);
        Assert.Equal(Now, s.GpuDisabledAt);
        Assert.Contains("0xC0000005", s.GpuDisabledReason);
        Assert.True(GpuCard.ShouldTest(s, Now.AddHours(1)));
        WorkerRequest? asked = null;
        var clipSeconds = 0.0;
        var test = await GpuCard.TestAsync(s, Card, new WorkerRunner { Launch = r => { asked = r; clipSeconds = TranscriptParts.Seconds(r.Inputs[0]); return Succeed(r); } });
        Assert.True(asked!.Gpu);
        Assert.Equal(GpuCard.ClipSeconds, clipSeconds, 1);
        Assert.False(File.Exists(asked.Inputs[0]));
        Assert.True(GpuCard.Apply(s, test, Now.AddHours(1)));
        Assert.True(s.UseGpu);
        Assert.Null(s.GpuDisabledReason);
        Assert.Null(GpuCard.Note(s, Now.AddHours(1)));
    }

    [Fact]
    public async Task TheClip_HoldsSpeechForTheWorker()
    {
        IReadOnlyList<(int Start, int End)>? spans = null;
        await GpuCard.TestAsync(Off(), Card, new WorkerRunner
        {
            Launch = r =>
            {
                var a = Decode.ReadWav(r.Inputs[0]);
                spans = EnergyVad.Detect(a, a.Length);
                return Succeed(r);
            },
        });
        Assert.Equal(2, spans!.Count); // without speech the worker would load the model and decode nothing
    }

    private AppSettings Off()
    {
        var s = Settings();
        GpuCard.TurnOff(s, "it failed", Now);
        return s;
    }

    [Theory]
    [InlineData(AccessViolation, GpuTestResult.Failed)]
    [InlineData(EndedByWindows, GpuTestResult.NotTested)]
    [InlineData(WorkerExit.NoMemory, GpuTestResult.NotTested)]
    [InlineData(unchecked((int)0xC0000142), GpuTestResult.NotTested)]
    public async Task TheTest_CountsOnlyARealFailure(int code, GpuTestResult expected)
    {
        var s = Off();
        var test = await GpuCard.TestAsync(s, Card, new WorkerRunner { Launch = _ => Exit(code) });
        Assert.Equal(expected, test.Result);
        Assert.False(GpuCard.Apply(s, test, Now.AddHours(1)));
        Assert.False(s.UseGpu);
        Assert.Equal(expected == GpuTestResult.Failed ? 2 : 1, s.GpuFailures.Count);
        Assert.True(GpuCard.ShouldTest(s, Now.AddHours(2)));
    }

    [Fact]
    public async Task TheTest_FailsWhenTheCardHangsOrVulkanDoesNotLoad_AndIsSkippedWithoutACard()
    {
        var hang = await GpuCard.TestAsync(Off(), Card, new WorkerRunner { Launch = _ => PowerShell("Start-Sleep 30") }, timeout: TimeSpan.FromSeconds(1)).WaitAsync(Wait);
        Assert.Equal(GpuTestResult.Failed, hang.Result);
        Assert.Equal(GpuTestResult.Failed, (await GpuCard.TestAsync(Off(), Card, new WorkerRunner { Launch = r => Succeed(r, "Cpu") })).Result);
        var never = new WorkerRunner { Launch = _ => throw new InvalidOperationException("must not start") };
        Assert.Equal(GpuTestResult.NotTested, (await GpuCard.TestAsync(Off(), NoCard, never)).Result);
        File.Delete(WhisperModels.Get("base").Path);
        Assert.Equal(GpuTestResult.NotTested, (await GpuCard.TestAsync(Off(), Card, never)).Result);
    }

    [Theory]
    [InlineData("medium", "large-v3-turbo")]
    [InlineData("tiny", "large-v3-turbo")]
    [InlineData("auto", "tiny")]
    public async Task TheTest_RunsWithAModelOnDisk_WhenTheChosenOneIsNot(string chosen, string onDisk)
    {
        File.Delete(WhisperModels.Get("base").Path);
        File.WriteAllBytes(WhisperModels.Get(onDisk).Path, new byte[4096]);
        var s = Off();
        s.WhisperModel = chosen;
        var test = await GpuCard.TestAsync(s, Card, new WorkerRunner { Launch = r => Succeed(r) });
        Assert.Equal((GpuTestResult.Works, onDisk), (test.Result, test.Model));
        Assert.True(GpuCard.Apply(s, test, Now));
        Assert.Equal(chosen, s.WhisperModel);
    }

    [Fact]
    public void RepeatedRealFailures_StayOnTheProcessor_AlsoWhenTheTestPassesInBetween_UntilTheyAreOld()
    {
        var s = Settings();
        var works = new GpuTest(GpuTestResult.Works, null, "base", 5);
        for (var day = 0; day < GpuCard.MaxFailures; day++)
        {
            var at = Now.AddDays(day);
            Assert.True(s.UseGpu);
            GpuCard.TurnOff(s, "it failed", at);
            if (day == GpuCard.MaxFailures - 1) break;
            Assert.True(GpuCard.ShouldTest(s, at));
            Assert.True(GpuCard.Apply(s, works, at.AddHours(1)));
        }
        var last = Now.AddDays(GpuCard.MaxFailures - 1);
        Assert.False(GpuCard.ShouldTest(s, last.AddHours(1)));
        Assert.Contains("failed 3 times", GpuCard.Note(s, last.AddHours(1)));
        // two weeks later they no longer count
        Assert.True(GpuCard.ShouldTest(s, last + GpuCard.FailureWindow));
        // the user's hand always wins, with a clean slate
        GpuCard.SetByHand(s, true);
        GpuCard.TurnOff(s, "it failed", last.AddHours(2));
        Assert.True(GpuCard.ShouldTest(s, last.AddHours(3)));
    }

    [Fact]
    public void SettingsOf138_AreTestedWhenRecBoxTurnedTheCardOff_NotWhenTheUserDid()
    {
        AppSettings Read(string json)
        {
            File.WriteAllText(AppPaths.SettingsFile, json);
            return SettingsStore.Load();
        }
        var auto = Read("{\"UseGpu\":false,\"GpuDisabledReason\":\"The graphics card (Vulkan) failed: (worker exit code 0x40010004)\"}");
        Assert.True(GpuCard.ShouldTest(auto, Now));
        Assert.Contains("0x40010004", GpuCard.Note(auto, Now));
        foreach (var json in new[] { "{\"UseGpu\":false}", "{\"UseGpu\":false,\"GpuDisabledReason\":null,\"GpuFailures\":null}" })
        {
            var hand = Read(json);
            Assert.False(GpuCard.ShouldTest(hand, Now));
            Assert.False(GpuCard.Apply(hand, new GpuTest(GpuTestResult.Works, null, "base", 5), Now));
            Assert.False(hand.UseGpu);
            Assert.Null(GpuCard.Note(hand, Now));
            Assert.Empty(hand.Clone().GpuFailures);
        }
    }

    [Fact]
    public void ACardSlowerThanTheProcessor_HasToBeatItInTheTest_AndIsNoFailure()
    {
        var s = Settings();
        s.Speeds["cpu:base"] = 4;
        var slower = GpuSpeed.Record(s, "Vulkan", "base", 60, 30);
        GpuCard.TurnOff(s, slower!, Now, failure: false);
        Assert.Empty(s.GpuFailures);
        Assert.True(GpuCard.ShouldTest(s, Now));
        Assert.False(GpuCard.Apply(s, new GpuTest(GpuTestResult.Works, null, "base", 3), Now));
        Assert.False(s.UseGpu);
        Assert.True(GpuCard.Apply(s, new GpuTest(GpuTestResult.Works, null, "base", 6), Now));
        Assert.True(s.UseGpu);
        Assert.Equal(6, s.Speeds["gpu:base"]);
        // a slow card the user turned on by hand, then a crash: the test only has to work
        s.Speeds["gpu:base"] = 1;
        GpuCard.TurnOff(s, "it failed", Now);
        Assert.True(GpuCard.Apply(s, new GpuTest(GpuTestResult.Works, null, "base", 3), Now));
    }

    // ================= 3: say it when recording starts, one click =================

    [Fact]
    public void AnIdleCard_IsNamed_OnlyWhileACardThatFitsIsOff()
    {
        var on = Settings();
        Assert.Null(GpuCard.IdleCard(on, Card, "vi"));
        Assert.Equal("NVIDIA GeForce RTX 3060", GpuCard.IdleCard(Off(), Card, "vi"));
        var hand = Settings();
        GpuCard.SetByHand(hand, false);
        Assert.Equal("NVIDIA GeForce RTX 3060", GpuCard.IdleCard(hand, Card, "vi"));
        Assert.Null(GpuCard.IdleCard(Off(), NoCard, "vi"));
        Assert.Null(GpuCard.IdleCard(Off(), Card with { Gpu = Card.Gpu! with { DedicatedBytes = Gb } }, "vi"));
        Assert.Null(GpuCard.IdleCard(Off(), Card with { VulkanLoader = false }, "vi"));
        var slow = Settings();
        slow.Speeds["cpu:large-v3-turbo"] = 4;
        slow.Speeds["gpu:large-v3-turbo"] = 2;
        GpuCard.TurnOff(slow, "slower", Now, failure: false);
        Assert.Null(GpuCard.IdleCard(slow, Card, "vi"));
    }

    [Fact]
    public async Task LiveText_MovesToTheCardDuringTheRecording_KeepsTheQueue_AndReportsANewFailure()
    {
        var cardFails = false;
        var configs = new List<LiveWorkerConfig>();
        var failures = new List<string>();
        var live = Live(c => { configs.Add(c); return new Worker(c, _ => null, x => x.Gpu && cardFails ? AccessViolation : null); }, failures, gpu: false);
        live.Enqueue(Chunk(1));
        live.Start();
        await Until(() => live.Lines.Count == 1);
        var card = new ModelChoice(WhisperModels.Get("small"), true, 2, "the card is on again");
        live.SwitchTo(card);
        live.Enqueue(Chunk(8));
        await Until(() => live.Lines.Count == 2);
        Assert.True(live.OnGpu);
        Assert.Equal("small", live.ModelKey);

        foreach (var time in new[] { 1, 2 })
        {
            cardFails = true;
            live.Enqueue(Chunk(8 + time * 4));
            await Until(() => live.Lines.Count == 2 + time);
            Assert.False(live.OnGpu);
            Assert.Equal(time, failures.Count);
            cardFails = false;
            live.SwitchTo(card);
            await Until(() => live.OnGpu);
        }
        var lines = await live.StopAsync(TimeSpan.FromSeconds(1));
        Assert.DoesNotContain(lines, l => l.IsNote);
        Assert.Equal(new[] { "processor", "card", "processor", "processor" }, lines.Select(l => l.Text.Split(' ')[^1]));
    }
}
