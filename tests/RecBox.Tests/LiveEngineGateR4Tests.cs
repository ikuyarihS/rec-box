using RecBox.Core.Transcription;
using Xunit;

namespace RecBox.Tests;

/// <summary>Round 4c (gate r4): the Settings line names the engine that ran, faster-whisper ok:false x3 is a crash
/// handled by whisper.cpp with the failed piece decoded again, a reply with junk in front of "@live" is parsed, the
/// faster-whisper model name is its own.</summary>
public class LiveEngineGateR4Tests
{
    private const string FwDir = @"D:\models\fw-large-v3-turbo";
    private const string VulkanDevice = "Vulkan1 = NVIDIA GeForce RTX 3060 Laptop GPU (discrete, 5.9 GB own memory)";

    private sealed class Fake : ILiveWorker
    {
        public required string Name { get; init; }
        public required LiveWorkerConfig Config { get; init; }
        /// <summary>Answers ok:false to this many requests first, then ok.</summary>
        public int FailFirst { get; init; }
        public string? DeviceText { get; init; }
        public List<long> Ids { get; } = new();
        public bool Disposed { get; private set; }
        public string? Runtime { get; private set; }
        public string? Device => DeviceText;

        public Task StartAsync(TimeSpan timeout, CancellationToken ct)
        {
            Runtime = Name;
            return Task.CompletedTask;
        }

        public Task<LiveReply> TranscribeAsync(LiveRequest request, TimeSpan timeout, CancellationToken ct)
        {
            int n;
            lock (Ids) { Ids.Add(request.Id); n = Ids.Count; }
            if (n <= FailFirst) return Task.FromResult(new LiveReply { Id = request.Id, Ok = false, Error = "CUDA failed with error out of memory" });
            return Task.FromResult(new LiveReply
            {
                Id = request.Id, Ok = true,
                Segments = { new WorkerSegment { Start = 0.5, End = 1.5, Text = " hello from " + Name + " piece " + request.Id } },
            });
        }

        public void Dispose() => Disposed = true;
    }

    private static (LiveEngines Engines, List<Fake> Made) Engines(int fwFailFirst)
    {
        var made = new List<Fake>();
        var engines = new LiveEngines(
            () => new FasterWhisperPlan(@"E:\py\python.exe", FwDir),
            c => { var f = new Fake { Name = c.Gpu ? "Vulkan" : "Cpu", Config = c, DeviceText = c.Gpu ? VulkanDevice : null }; lock (made) made.Add(f); return f; },
            (_, c) => { var f = new Fake { Name = FasterWhisperLive.Runtime, Config = c, FailFirst = fwFailFirst, DeviceText = "CUDA device 0 (faster-whisper)" }; lock (made) made.Add(f); return f; });
        return (engines, made);
    }

    private static LiveWorkerConfig Config() => new("m.bin", "base", true, "vi", 4);

    [Fact]
    public async Task FasterWhisper_ThreeOkFalseInARow_WhisperCppTakesOver_FailedPieceDecodedAgain()
    {
        var (engines, made) = Engines(fwFailFirst: int.MaxValue);
        using var w = engines.Create(Config());
        Assert.IsType<FallbackLiveWorker>(w);
        await w.StartAsync(TimeSpan.FromSeconds(5), CancellationToken.None);

        var reply = await w.TranscribeAsync(new LiveRequest { Id = 7, Input = "chunk-7.wav", Language = "vi" }, TimeSpan.FromSeconds(5), CancellationToken.None);

        var fw = made.Single(f => f.Name == FasterWhisperLive.Runtime);
        var cpp = made.Single(f => f.Name == "Vulkan");
        Assert.Equal(FallbackLiveWorker.MaxFailedReplies, fw.Ids.Count);
        Assert.True(fw.Disposed);
        Assert.Equal(new long[] { 7 }, cpp.Ids);
        Assert.True(reply.Ok);
        Assert.Equal(7, reply.Id);
        Assert.Contains("hello from Vulkan", reply.Segments[0].Text);
        Assert.False(((FallbackLiveWorker)w).OnFasterWhisper);
        Assert.Null(((FallbackLiveWorker)w).RunningModelName);
        Assert.Equal(LiveEngines.MaxFasterWhisperFailures, engines.Failures);
        Assert.Null(engines.PlanFor(Config())); // the next worker start stays on whisper.cpp

        var next = await w.TranscribeAsync(new LiveRequest { Id = 8, Input = "chunk-8.wav", Language = "vi" }, TimeSpan.FromSeconds(5), CancellationToken.None);
        Assert.True(next.Ok);
        Assert.Equal(new long[] { 7, 8 }, cpp.Ids);
    }

    [Fact]
    public async Task FasterWhisper_TwoOkFalseThenOk_StaysOnFasterWhisper_PieceNotSkipped()
    {
        var (engines, made) = Engines(fwFailFirst: FallbackLiveWorker.MaxFailedReplies - 1);
        using var w = engines.Create(Config());
        await w.StartAsync(TimeSpan.FromSeconds(5), CancellationToken.None);

        var reply = await w.TranscribeAsync(new LiveRequest { Id = 3, Input = "chunk-3.wav", Language = "vi" }, TimeSpan.FromSeconds(5), CancellationToken.None);

        Assert.True(reply.Ok);
        Assert.Contains("faster-whisper", reply.Segments[0].Text);
        Assert.DoesNotContain(made, f => f.Name == "Vulkan");
        Assert.Equal(0, engines.Failures);
        Assert.True(((FallbackLiveWorker)w).OnFasterWhisper);
    }

    [Fact]
    public async Task LiveTranscriber_FasterWhisperAllOkFalse_LinesFromWhisperCpp_SettingsLineFollows()
    {
        var (engines, made) = Engines(fwFailFirst: int.MaxValue);
        var live = new LiveTranscriber(new LiveTranscriberOptions
        {
            Choice = new ModelChoice(WhisperModels.Get("base"), true, 1, "test"),
            Clock = () => TimeSpan.FromSeconds(1000),
            WorkerFactory = engines.Create,
            GpuEngines = () => Array.Empty<string>(),
            TempDir = Path.Combine(Path.GetTempPath(), "recbox-r4c-" + Guid.NewGuid().ToString("N")),
        });
        live.Start();
        live.Enqueue(new SpeechChunk(LiveSource.Speaker, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5), new float[4 * 16000]));
        var until = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < until && !live.Lines.Any(l => l.Text.Contains("hello from"))) await Task.Delay(100);
        var engineLine = live.EngineLine;
        var model = live.ModelName;
        await live.StopAsync(TimeSpan.FromSeconds(1));

        Assert.Contains(live.Lines, l => l.Text.Contains("hello from Vulkan"));
        Assert.DoesNotContain(live.Lines, l => l.Text.Contains("hello from " + FasterWhisperLive.Runtime));
        Assert.Equal(FallbackLiveWorker.MaxFailedReplies, made.Single(f => f.Name == FasterWhisperLive.Runtime).Ids.Count);
        Assert.Equal("Base", model, ignoreCase: true);
        Assert.Contains("whisper.cpp", engineLine);
        Assert.Contains("Vulkan", engineLine);
        Assert.DoesNotContain("faster-whisper", engineLine);
    }

    [Fact]
    public async Task LiveTranscriber_OnFasterWhisper_SettingsLineNamesIt_ModelIsItsOwn()
    {
        var (engines, _) = Engines(fwFailFirst: 0);
        var live = new LiveTranscriber(new LiveTranscriberOptions
        {
            Choice = new ModelChoice(WhisperModels.Get("base"), true, 1, "test"),
            Clock = () => TimeSpan.FromSeconds(1000),
            WorkerFactory = engines.Create,
            GpuEngines = () => Array.Empty<string>(),
            TempDir = Path.Combine(Path.GetTempPath(), "recbox-r4c-" + Guid.NewGuid().ToString("N")),
        });
        live.Start();
        live.Enqueue(new SpeechChunk(LiveSource.Speaker, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5), new float[4 * 16000]));
        var until = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < until && !live.Lines.Any(l => l.Text.Contains("hello from"))) await Task.Delay(100);
        var engineLine = live.EngineLine;
        var model = live.ModelName;
        var status = live.Status;
        await live.StopAsync(TimeSpan.FromSeconds(1));

        Assert.Equal("Large v3 Turbo", model);
        Assert.StartsWith("Large v3 Turbo", engineLine);
        Assert.Contains("faster-whisper", engineLine);
        Assert.Contains("CUDA", engineLine);
        Assert.Contains("Large v3 Turbo", status);
        Assert.DoesNotContain("Base", status);
    }

    [Fact]
    public void Engine_NamesTheEngineThatRan()
    {
        Assert.Contains("faster-whisper", DeviceName.Engine(FasterWhisperLive.Runtime));
        Assert.Contains("CUDA", DeviceName.Engine(FasterWhisperLive.Runtime));
        Assert.Contains("whisper.cpp", DeviceName.Engine("Vulkan"));
        Assert.Contains("Vulkan", DeviceName.Engine("Vulkan"));
        Assert.Contains("whisper.cpp", DeviceName.Engine("Cpu"));
        Assert.Contains("CPU", DeviceName.Engine("CpuNoAvx"));
        Assert.DoesNotContain("faster-whisper", DeviceName.Engine("Cpu"));
        Assert.Null(DeviceName.Engine(null));
    }

    [Theory]
    [InlineData(@"D:\models\fw-large-v3-turbo", "Large v3 Turbo")]
    [InlineData(@"D:\models\fw-large-v3-turbo\", "Large v3 Turbo")]
    [InlineData(@"D:\hf\faster-whisper-large-v3", "Large v3")]
    [InlineData(@"D:\models\fw-medium", "Medium")]
    public void FasterWhisperModelName_IsTheFolderItRuns(string dir, string expected) =>
        Assert.Equal(expected, FasterWhisperLive.ModelName(dir));

    [Theory]
    [InlineData("@live {\"id\":3,\"ok\":true}", "{\"id\":3,\"ok\":true}")]
    [InlineData("junk without newline@live {\"id\":4}", "{\"id\":4}")]
    [InlineData("\u00ef\u00bf\u00bdW0101 cuda warning @live {\"id\":5}", "{\"id\":5}")]
    [InlineData("faster-whisper loaded", null)]
    [InlineData("@ready {\"ok\":true}", null)]
    public void ReplyLine_MarkerFoundInsideTheLine(string line, string? expected) =>
        Assert.Equal(expected, ProcessLiveWorker.LivePayload(line));
}
