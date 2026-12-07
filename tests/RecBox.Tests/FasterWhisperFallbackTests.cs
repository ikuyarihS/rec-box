using System.Diagnostics;
using RecBox.Core.Transcription;
using Xunit;

namespace RecBox.Tests;

/// <summary>Gate 1 of round 4b: a faster-whisper crash falls back to whisper.cpp on the card; run-hidden sees the worker.</summary>
public class FasterWhisperFallbackTests
{
    private sealed class Fake : ILiveWorker
    {
        public required string Name { get; init; }
        public required LiveWorkerConfig Config { get; init; }
        public bool Crash { get; init; }
        public string? Runtime { get; private set; }
        public string? Device => null;

        public Task StartAsync(TimeSpan timeout, CancellationToken ct)
        {
            Runtime = Name;
            return Task.CompletedTask;
        }

        public Task<LiveReply> TranscribeAsync(LiveRequest request, TimeSpan timeout, CancellationToken ct)
        {
            if (Crash) throw new LiveWorkerCrashedException("fake faster-whisper crash", 1);
            return Task.FromResult(new LiveReply
            {
                Id = request.Id, Ok = true,
                Segments = { new WorkerSegment { Start = 0.5, End = 1.5, Text = " hello from " + Name } },
            });
        }

        public void Dispose() { }
    }

    [Fact]
    public async Task FasterWhisperCrash_KeepsTheCard_NextEngineIsWhisperCppVulkan()
    {
        var made = new List<Fake>();
        var engines = new LiveEngines(
            () => new FasterWhisperPlan(@"E:\py\python.exe", @"D:\models\fw"),
            c => { var f = new Fake { Name = c.Gpu ? "Vulkan" : "Cpu", Config = c }; lock (made) made.Add(f); return f; },
            (_, c) => { var f = new Fake { Name = FasterWhisperLive.Runtime, Config = c, Crash = true }; lock (made) made.Add(f); return f; });
        string? gpuFailed = null;
        var live = new LiveTranscriber(new LiveTranscriberOptions
        {
            Choice = new ModelChoice(WhisperModels.Get("base"), true, 1, "test"),
            Clock = () => TimeSpan.FromSeconds(1000),
            WorkerFactory = engines.Create,
            GpuEngines = () => Array.Empty<string>(),
            TempDir = Path.Combine(Path.GetTempPath(), "recbox-fwfb-" + Guid.NewGuid().ToString("N")),
        });
        live.GpuFailed += r => gpuFailed = r;
        // one piece at a time (queued pieces would be merged into one decode): a new piece every 0.3 s until a line comes
        live.Start();
        var until = DateTime.UtcNow.AddSeconds(30);
        for (var i = 0; DateTime.UtcNow < until && !live.Lines.Any(l => l.Text.Contains("hello from")); i++)
        {
            var start = 1 + i * 5;
            live.Enqueue(new SpeechChunk(LiveSource.Mic, TimeSpan.FromSeconds(start), TimeSpan.FromSeconds(start + 4), new float[4 * 16000]));
            await Task.Delay(300);
        }
        await live.StopAsync(TimeSpan.FromSeconds(1));

        Assert.Null(gpuFailed);
        Assert.Equal(LiveEngines.MaxFasterWhisperFailures, engines.Failures);
        List<Fake> all;
        lock (made) all = made.ToList();
        Assert.All(all, f => Assert.True(f.Config.Gpu, $"{f.Name} was started off the graphics card"));
        Assert.Equal(LiveEngines.MaxFasterWhisperFailures, all.Count(f => f.Name == FasterWhisperLive.Runtime));
        Assert.Contains(all, f => f.Name == "Vulkan");
        Assert.DoesNotContain(all, f => f.Name == "Cpu");
        Assert.Contains(live.Lines, l => l.Text.Contains("hello from Vulkan"));
    }

    [Fact]
    public void FasterWhisperLaunch_IsBusyForRunHidden()
    {
        var psi = FasterWhisperLive.Launch(new FasterWhisperPlan(@"E:\Programs\Python\Python312\python.exe", @"D:\models\fw-large-v3-turbo"),
            new LiveWorkerConfig("m.bin", "large-v3-turbo", true, "vi,ja", 4), FasterWhisperLive.ScriptFile(), 1234);
        var cmd = string.Join(" ", new[] { psi.FileName }.Concat(psi.ArgumentList));
        Assert.Matches(@"live\.py", cmd);

        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "tools", "run-hidden.ps1"))) dir = dir.Parent;
        Assert.NotNull(dir);
        var ps = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (var a in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", Path.Combine(dir!.FullName, "tools", "run-hidden.ps1"),
                                  "-BusyTestName", "python.exe", "-BusyTestCommandLine", cmd })
            ps.ArgumentList.Add(a);
        using var p = Process.Start(ps)!;
        var output = p.StandardOutput.ReadToEndAsync();
        Assert.True(p.WaitForExit(60000), "run-hidden busy test did not end");
        Assert.StartsWith("busy: kit python.exe", output.GetAwaiter().GetResult().Trim());
    }
}
