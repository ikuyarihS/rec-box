using System.Diagnostics;
using RecBox.Core.Transcription;
using Xunit;

namespace RecBox.Tests;

public class FasterWhisperLiveTests
{
    private static readonly LiveWorkerConfig Gpu = new(@"C:\m\ggml-large-v3-turbo-q5_0.bin", "large-v3-turbo", true, "vi,ja", 8);
    private static readonly LiveWorkerConfig Cpu = Gpu with { Gpu = false };
    private const string Py = @"E:\Programs\Python\Python312\python.exe";
    private const string Model = @"D:\models\fw-large-v3-turbo";

    private static HashSet<string> Kit() => new(StringComparer.OrdinalIgnoreCase)
    {
        Py,
        @"E:\Programs\Python\Python312\Lib\site-packages\faster_whisper\__init__.py",
        @"E:\Programs\Python\Python312\Lib\site-packages\ctranslate2\__init__.py",
        Model + @"\model.bin", Model + @"\config.json", Model + @"\tokenizer.json",
    };

    private static string? NoEnv(string _) => null;

    [Fact]
    public void Find_KitPythonAndModel_GivesThePlan()
    {
        var files = Kit();
        var plan = FasterWhisperLive.Find(files.Contains, NoEnv);
        Assert.Equal(new FasterWhisperPlan(Py, Model), plan);
    }

    [Theory]
    [InlineData(@"E:\Programs\Python\Python312\Lib\site-packages\faster_whisper\__init__.py")]
    [InlineData(@"E:\Programs\Python\Python312\Lib\site-packages\ctranslate2\__init__.py")]
    [InlineData(@"D:\models\fw-large-v3-turbo\model.bin")]
    [InlineData(Py)]
    public void Find_AnyPieceMissing_GivesNull(string missing)
    {
        var files = Kit();
        files.Remove(missing);
        Assert.Null(FasterWhisperLive.Find(files.Contains, NoEnv));
    }

    [Fact]
    public void Find_OffSwitchAndEnvOverrides()
    {
        var files = Kit();
        Assert.Null(FasterWhisperLive.Find(files.Contains, n => n == FasterWhisperLive.EnvOff ? "1" : null));
        files.Add(@"F:\other\model.bin"); files.Add(@"F:\other\config.json"); files.Add(@"F:\other\tokenizer.json");
        var plan = FasterWhisperLive.Find(files.Contains, n => n == FasterWhisperLive.EnvModel ? @"F:\other" : null);
        Assert.Equal(@"F:\other", plan!.ModelDir);
    }

    [Fact]
    public void Launch_IsHiddenIsolatedOfflineAndWatchesRecBox()
    {
        var psi = FasterWhisperLive.Launch(new FasterWhisperPlan(Py, Model), Gpu, @"T:\w.py", 4242);
        Assert.True(psi.CreateNoWindow);
        Assert.False(psi.UseShellExecute);
        Assert.Equal(ProcessWindowStyle.Hidden, psi.WindowStyle);
        Assert.Equal(Py, psi.FileName);
        var a = psi.ArgumentList.ToList();
        Assert.Equal(new[] { "-I", "-X", "utf8", "-u", @"T:\w.py" }, a.Take(5));
        Assert.Equal(Model, a[a.IndexOf("--model") + 1]);
        Assert.Equal("vi,ja", a[a.IndexOf("--language") + 1]);
        Assert.Equal("int8_float16", a[a.IndexOf("--compute") + 1]);
        Assert.Equal("4242", a[a.IndexOf("--parent") + 1]);
        Assert.Equal("1", psi.Environment["HF_HUB_OFFLINE"]);
    }

    [Fact]
    public void Script_SpeaksTheLiveWorkerProtocol()
    {
        var s = FasterWhisperLive.Script;
        foreach (var key in new[] { "'@ready'", "'@live'", "'segments'", "'noSpeech'", "'avgLogprob'", "'languageProbability'", "'detected'", "'language'", "'ms'",
                     "device='cuda'", "beam_size=5", "condition_on_previous_text=False", "watch_parent", "live piece" })
            Assert.Contains(key, s);
        Assert.DoesNotContain("\"\"\"", s);
    }

    [Fact]
    public void PieceTiming_SaysWhereTheTimeGoes()
    {
        var line = LivePieceTiming.Format(7, 4.0, 2734, 3, 1200, 15, 1500, 0, Decode.DescribeLive());
        Assert.Equal("live piece 7: 4.0 s audio, 2734 ms (684 ms per audio second): read 3 ms, language detection 1200 ms, setup 15 ms, " +
                     "encode+decode 1500 ms, full-window retry 0 ms; " + Decode.DescribeLive(), line);
        Assert.Equal(0, LivePieceTiming.PerAudioSecond(100, 0));
    }

    [Fact]
    public void LiveDecode_IsGreedyWithoutTemperatureFallback_TranscriptKeepsBeam()
    {
        Assert.Contains("greedy", Decode.DescribeLive());
        Assert.Contains("no temperature fallback", Decode.DescribeLive());
        Assert.Contains("beam 5", Decode.Describe(true));
    }

    [Fact]
    public void OnGpu_CountsFasterWhisperCuda_SoLiveTextNeverDropsToTheProcessor()
    {
        Assert.True(Decode.OnGpu(FasterWhisperLive.Runtime));
        Assert.True(Decode.OnGpu("Vulkan"));
        Assert.False(Decode.OnGpu("Cpu"));
        Assert.False(Decode.OnGpu(null));
    }

    private sealed class Fake : ILiveWorker
    {
        public string Name = "";
        public bool FailStart;
        public bool CrashOnTranscribe;
        public bool Disposed;
        public string? Runtime => Name;
        public Task StartAsync(TimeSpan timeout, CancellationToken ct) =>
            FailStart ? Task.FromException(new LiveWorkerCrashedException("no CUDA")) : Task.CompletedTask;
        public Task<LiveReply> TranscribeAsync(LiveRequest request, TimeSpan timeout, CancellationToken ct) =>
            CrashOnTranscribe ? Task.FromException<LiveReply>(new LiveWorkerCrashedException("gone")) : Task.FromResult(new LiveReply { Id = request.Id, Ok = true });
        public void Dispose() => Disposed = true;
    }

    private static (LiveEngines Engines, List<Fake> Made) Engines(bool fwFailsStart = false, bool fwCrashes = false, bool found = true)
    {
        var made = new List<Fake>();
        var e = new LiveEngines(
            () => found ? new FasterWhisperPlan(Py, Model) : null,
            _ => { var f = new Fake { Name = "Vulkan" }; made.Add(f); return f; },
            (_, _) => { var f = new Fake { Name = FasterWhisperLive.Runtime, FailStart = fwFailsStart, CrashOnTranscribe = fwCrashes }; made.Add(f); return f; });
        return (e, made);
    }

    [Fact]
    public async Task Engine_FasterWhisperWhenFound_AndSaysWhichRan()
    {
        var (e, _) = Engines();
        using var w = e.Create(Gpu);
        await w.StartAsync(TimeSpan.FromSeconds(1), CancellationToken.None);
        Assert.Equal(FasterWhisperLive.Runtime, w.Runtime);
        Assert.True((await w.TranscribeAsync(new LiveRequest { Id = 3 }, TimeSpan.FromSeconds(1), CancellationToken.None)).Ok);
    }

    [Fact]
    public async Task Engine_NotFoundOrCpu_IsWhisperCpp()
    {
        var (none, _) = Engines(found: false);
        using var a = none.Create(Gpu);
        await a.StartAsync(TimeSpan.FromSeconds(1), CancellationToken.None);
        Assert.Equal("Vulkan", a.Runtime);
        var (e, made) = Engines();
        using var b = e.Create(Cpu);
        await b.StartAsync(TimeSpan.FromSeconds(1), CancellationToken.None);
        Assert.Equal("Vulkan", b.Runtime);
        Assert.DoesNotContain(made, f => f.Name == FasterWhisperLive.Runtime);
    }

    [Fact]
    public async Task Engine_FasterWhisperFailsToStart_FallsBackNowAndAfterwards()
    {
        var (e, made) = Engines(fwFailsStart: true);
        using var w = e.Create(Gpu);
        await w.StartAsync(TimeSpan.FromSeconds(1), CancellationToken.None);
        Assert.Equal("Vulkan", w.Runtime);
        Assert.True(made[0].Disposed);
        using var next = e.Create(Gpu);
        await next.StartAsync(TimeSpan.FromSeconds(1), CancellationToken.None);
        Assert.Equal("Vulkan", next.Runtime);
        Assert.Equal(1, made.Count(f => f.Name == FasterWhisperLive.Runtime));
    }

    [Fact]
    public async Task Engine_FasterWhisperCrashesTwice_NextRestartIsWhisperCpp()
    {
        var (e, made) = Engines(fwCrashes: true);
        for (var i = 0; i < LiveEngines.MaxFasterWhisperFailures; i++)
        {
            using var w = e.Create(Gpu);
            await w.StartAsync(TimeSpan.FromSeconds(1), CancellationToken.None);
            Assert.Equal(FasterWhisperLive.Runtime, w.Runtime);
            await Assert.ThrowsAsync<LiveWorkerCrashedException>(() => w.TranscribeAsync(new LiveRequest(), TimeSpan.FromSeconds(1), CancellationToken.None));
        }
        using var last = e.Create(Gpu);
        await last.StartAsync(TimeSpan.FromSeconds(1), CancellationToken.None);
        Assert.Equal("Vulkan", last.Runtime);
    }
}
