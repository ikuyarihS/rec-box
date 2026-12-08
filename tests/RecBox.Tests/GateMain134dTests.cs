using RecBox.Core.Transcription;
using Xunit;

namespace RecBox.Tests;

/// <summary>
/// 1.3.4 round d (GATE-main-134): the filler family as whole lines only, a reduced decode that throws is retried with
/// the full window, a failed new state frees the held ones, a requeued batch is counted merged once, a crash retry
/// answered ok:false lets go of its pieces, a reused worker script is never cleaned up, a read-only kit file never
/// crashes a replay.
/// </summary>
public class GateMain134dTests
{
    [Theory]
    [InlineData("ご視聴ください")]
    [InlineData("ご視聴ください。")]
    [InlineData(" ご視聴ありがとうございました！ ")]
    [InlineData("視聴して頂きありがとうございました")]
    [InlineData("ご視聴いただきありがとうございました")]
    [InlineData("最後までご視聴いただきありがとうございました。")]
    [InlineData("視聴ありがとうございました")]
    [InlineData("ご視聴ありがとうございます")]
    [InlineData("チャンネル登録よろしくお願いします")]
    [InlineData("ご視聴ありがとうございました。チャンネル登録お願いします!")]
    [InlineData("ご視聴、ありがとうございました！")]
    [InlineData("ご視聴いただき、ありがとうございました")]
    [InlineData("チャンネル登録、よろしくお願いします")]
    [InlineData("ご視聴 ありがとうございました")]
    [InlineData("御視聴ありがとうございました")]
    public void ViewingFamily_AsTheWholeLine_IsDropped(string text)
    {
        Assert.True(TranscriptFilter.ViewingFiller(text));
        Assert.True(TranscriptFilter.Hallucinated(text));
    }

    [Theory]
    [InlineData("来週までに資料をご視聴いただき、フィードバックをお願いします")]
    [InlineData("デモ動画はご視聴いただけましたか")]
    [InlineData("録画は後でご視聴になれます")]
    [InlineData("録画をご視聴ください")]
    [InlineData("チャンネル登録者数が増えました")]
    [InlineData("ご視聴ありがとうございました、では次の議題に入ります")]
    public void ViewingWord_InsideRealSpeech_IsKept(string text)
    {
        Assert.False(TranscriptFilter.ViewingFiller(text));
        Assert.False(TranscriptFilter.Hallucinated(text));
    }

    private static WorkerSegment Seg(string text) => new() { Start = 0.2, End = 3.8, Text = text, AvgLogprob = -0.2f, NoSpeech = 0.05f };

    [Fact]
    public void ReducedDecodeThatThrows_IsDecodedOnceMoreWithTheFullWindow()
    {
        var asked = new List<int>();
        var r = LiveAudioContext.DecodeGuarded(256, c =>
        {
            asked.Add(c);
            if (c < LiveAudioContext.Full) throw new InvalidOperationException("state failed");
            return new List<WorkerSegment> { Seg("xin chào") };
        });
        Assert.Equal(new[] { 256, LiveAudioContext.Full }, asked);
        Assert.Equal("xin chào", Assert.Single(r.Segments).Text);
        Assert.Contains("failed (state failed)", r.Retry);
    }

    [Fact]
    public void FullWindowDecodeThatThrows_IsNotRetried()
    {
        var asked = new List<int>();
        Assert.Throws<InvalidOperationException>(() => LiveAudioContext.DecodeGuarded(LiveAudioContext.Full, c =>
        {
            asked.Add(c);
            throw new InvalidOperationException("boom");
        }));
        Assert.Equal(new[] { LiveAudioContext.Full }, asked);
    }

    [Fact]
    public void ReducedDecode_GoodIsKept_EmptyIsRetried()
    {
        var good = LiveAudioContext.DecodeGuarded(256, _ => new List<WorkerSegment> { Seg("hello") });
        Assert.Null(good.Retry);
        var asked = new List<int>();
        var empty = LiveAudioContext.DecodeGuarded(512, c => { asked.Add(c); return c < LiveAudioContext.Full ? new List<WorkerSegment>() : new List<WorkerSegment> { Seg("hello") }; });
        Assert.Equal("came back empty", empty.Retry);
        Assert.Equal(new[] { 512, LiveAudioContext.Full }, asked);
    }

    [Fact]
    public void NewStateThatFails_FreesTheHeldStates_AndIsBuiltOnceMore()
    {
        var calls = 0;
        var frees = 0;
        var logs = new List<string>();
        var v = LiveAudioContext.BuildFreeingOnFailure(() => { if (calls++ == 0) throw new InvalidOperationException("out of memory"); return "state"; },
            () => { frees++; return 4; }, logs.Add);
        Assert.Equal("state", v);
        Assert.Equal(2, calls);
        Assert.Equal(1, frees);
        Assert.Contains("freed 4", Assert.Single(logs));
    }

    [Fact]
    public void NewStateThatFails_WithNothingHeld_KeepsTheError()
    {
        var calls = 0;
        Assert.Throws<InvalidOperationException>(() => LiveAudioContext.BuildFreeingOnFailure<string>(() => { calls++; throw new InvalidOperationException("x"); }, () => 0, _ => { }));
        Assert.Equal(1, calls);
    }

    [Fact]
    public void ReadOnlyKitFile_IsRemoved_NeverThrows()
    {
        var dir = Directory.CreateTempSubdirectory("recbox-134d-");
        var f = Path.Combine(dir.FullName, "live-kit.txt");
        File.WriteAllText(f, "x");
        File.SetAttributes(f, FileAttributes.ReadOnly);
        try
        {
            Assert.Null(ReplayFiles.TryRemove(f));
            Assert.False(File.Exists(f));
            Assert.Null(ReplayFiles.TryRemove(f));
        }
        finally
        {
            if (File.Exists(f)) File.SetAttributes(f, FileAttributes.Normal);
            dir.Delete(true);
        }
    }

    [Fact]
    public void StaleScripts_OnlyAnOldOtherVersionGoes()
    {
        var dir = Directory.CreateTempSubdirectory("recbox-134d-");
        try
        {
            string Make(string name, double ageDays)
            {
                var p = Path.Combine(dir.FullName, name);
                File.WriteAllText(p, "#");
                File.SetLastWriteTimeUtc(p, DateTime.UtcNow.AddDays(-ageDays));
                return p;
            }
            var old = Make("recbox-fw-aaaaaaaaaaaa-live.py", 3);
            var keep = Make("recbox-fw-bbbbbbbbbbbb-live.py", 3);
            var touched = Make("recbox-fw-cccccccccccc-live.py", 0);
            var other = Make("notes.py", 5);
            var readOnly = Make("recbox-fw-dddddddddddd-live.py", 3);
            File.SetAttributes(readOnly, FileAttributes.ReadOnly);
            Assert.Equal(2, FasterWhisperLive.RemoveStaleScripts(dir.FullName, keep, DateTime.UtcNow));
            Assert.False(File.Exists(old));
            Assert.False(File.Exists(readOnly));
            Assert.True(File.Exists(keep));
            Assert.True(File.Exists(touched));
            Assert.True(File.Exists(other));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void ReusedScript_IsTouched_SoAnotherVersionsCleanUpKeepsIt()
    {
        var dir = Directory.CreateTempSubdirectory("recbox-134d-script-");
        try
        {
            var path = FasterWhisperLive.ScriptFile(dir.FullName);
            Assert.StartsWith(dir.FullName, path);
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-3));
            Assert.Equal(path, FasterWhisperLive.ScriptFile(dir.FullName));
            Assert.True(File.GetLastWriteTimeUtc(path) > DateTime.UtcNow.AddDays(-1));
        }
        finally { dir.Delete(true); }
    }

    // gate 134d NOTE 4: the run-hidden GPU guard with WMI failing falls back to process names and never fails open
    [Theory]
    [InlineData("RecBox.exe,notepad.exe", true)]
    [InlineData("python.exe", true)]
    [InlineData("notepad.exe,explorer.exe", false)]
    public void RunHiddenGuard_WmiFails_FallsBackToProcessNames(string names, bool busy)
    {
        var dir = AppContext.BaseDirectory;
        string? script = null;
        for (var d = new DirectoryInfo(dir); d != null && script == null; d = d.Parent)
        {
            var c = Path.Combine(d.FullName, "tools", "run-hidden.ps1");
            if (File.Exists(c)) script = c;
        }
        Assert.NotNull(script);
        var psi = new System.Diagnostics.ProcessStartInfo("powershell.exe")
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
        };
        foreach (var a in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", script!, "-BusyTestWmiFail", "-BusyTestProcessNames", names })
            psi.ArgumentList.Add(a);
        using var p = System.Diagnostics.Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
        p.WaitForExit(60000);
        Assert.Contains("process-name check", output);
        if (busy) Assert.Contains("busy: ", output); else Assert.Contains("not busy", output);
    }

    private sealed class Worker : ILiveWorker
    {
        private readonly bool _gpu;
        private readonly Func<LiveRequest, LiveReply> _answer;
        public Worker(bool gpu, Func<LiveRequest, LiveReply> answer) { _gpu = gpu; _answer = answer; }
        public string? Runtime { get; private set; }
        public string? Device => _gpu ? "Vulkan device" : null;

        public Task StartAsync(TimeSpan timeout, CancellationToken ct)
        {
            Runtime = _gpu ? "Vulkan" : "Cpu";
            return Task.CompletedTask;
        }

        public Task<LiveReply> TranscribeAsync(LiveRequest request, TimeSpan timeout, CancellationToken ct) => Task.FromResult(_answer(request));

        public void Dispose() { }
    }

    private static LiveReply Ok(LiveRequest r)
    {
        var reply = new LiveReply { Id = r.Id, Ok = true, Language = "en" };
        reply.Segments.Add(new WorkerSegment { Start = 0.2, End = 3.8, Text = "hello again", AvgLogprob = -0.2f, NoSpeech = 0.05f });
        return reply;
    }

    private static async Task<(LiveTranscriber Live, int Calls)> RunLive(int pieces, Func<int, LiveRequest, LiveReply> answer, Func<LiveTranscriber, int, bool> done)
    {
        var calls = 0;
        var live = new LiveTranscriber(new LiveTranscriberOptions
        {
            Choice = new ModelChoice(WhisperModels.Get("base"), true, 1, "test"),
            Clock = () => TimeSpan.FromSeconds(1000),
            WorkerFactory = c => new Worker(c.Gpu, r => answer(Interlocked.Increment(ref calls), r)),
            GpuEngines = () => Array.Empty<string>(),
            TempDir = Path.Combine(Path.GetTempPath(), "recbox-134d-" + Guid.NewGuid().ToString("N")),
        });
        for (var i = 0; i < pieces; i++)
            live.Enqueue(new SpeechChunk(LiveSource.Speaker, TimeSpan.FromSeconds(1 + 3 * i), TimeSpan.FromSeconds(4 + 3 * i), new float[3 * 16000]));
        live.Start();
        var until = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < until && !done(live, Volatile.Read(ref calls))) await Task.Delay(100);
        await live.StopAsync(TimeSpan.FromSeconds(2));
        return (live, Volatile.Read(ref calls));
    }

    [Fact]
    public async Task RequeuedMergedBatch_IsCountedMergedOnce()
    {
        var (live, calls) = await RunLive(3,
            (n, r) => n == 1 ? throw new LiveWorkerCrashedException($"Vulkan died on piece {r.Id}", -1073741819) : Ok(r),
            (l, n) => n >= 2 && l.Lines.Any(x => !x.IsNote && x.Text.Contains("hello again")));

        Assert.Equal(2, calls);
        Assert.Contains(live.Lines, l => !l.IsNote && l.Text.Contains("hello again"));
        Assert.Equal(2, live.MergedChunks);
    }

    [Fact]
    public async Task CrashRetryAnsweredNotOk_LetsGoOfItsPieces()
    {
        var (live, calls) = await RunLive(1,
            (n, r) => n == 1 ? throw new LiveWorkerCrashedException($"Vulkan died on piece {r.Id}", -1073741819) : new LiveReply { Id = r.Id, Ok = false, Error = "boom" },
            (l, n) => n >= 2 && l.CrashRetriesHeld == 0);

        Assert.Equal(2, calls);
        Assert.Equal(0, live.CrashRetriesHeld);
        Assert.Contains(live.Lines, l => l.IsNote);
    }
}
