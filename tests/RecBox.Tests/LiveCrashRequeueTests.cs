using RecBox.Core.Transcription;
using Xunit;

namespace RecBox.Tests;

/// <summary>1.3.4 gate 1: a piece that crashes faster-whisper every time is decoded by whisper.cpp, never noted lost.</summary>
public class LiveCrashRequeueTests
{
    private sealed class Worker : ILiveWorker
    {
        public required string Name { get; init; }
        public int CrashFirst { get; set; }
        public string? Runtime { get; private set; }
        public string? Device => Name == "Cpu" ? null : Name + " device";

        public Task StartAsync(TimeSpan timeout, CancellationToken ct)
        {
            Runtime = Name;
            return Task.CompletedTask;
        }

        public Task<LiveReply> TranscribeAsync(LiveRequest request, TimeSpan timeout, CancellationToken ct)
        {
            if (CrashFirst > 0)
            {
                CrashFirst--;
                throw new LiveWorkerCrashedException($"{Name} died on piece {request.Id}", -1073741819);
            }
            var reply = new LiveReply { Id = request.Id, Ok = true, Language = "en" };
            reply.Segments.Add(new WorkerSegment { Start = 0.2, End = 3.8, Text = $"hello from {Name}", AvgLogprob = -0.2f, NoSpeech = 0.05f });
            return Task.FromResult(reply);
        }

        public void Dispose() { }
    }

    private static async Task<(List<LiveLine> Lines, LiveTranscriber Live, LiveEngines Engines)> Run(int vulkanCrashFirst)
    {
        var engines = new LiveEngines(
            () => new FasterWhisperPlan(@"E:\py\python.exe", @"D:\models\fw-large-v3-turbo"),
            c => new Worker { Name = c.Gpu ? "Vulkan" : "Cpu", CrashFirst = c.Gpu ? vulkanCrashFirst : 0 },
            (_, c) => new Worker { Name = FasterWhisperLive.Runtime, CrashFirst = int.MaxValue });
        var live = new LiveTranscriber(new LiveTranscriberOptions
        {
            Choice = new ModelChoice(WhisperModels.Get("base"), true, 1, "test"),
            Clock = () => TimeSpan.FromSeconds(1000),
            WorkerFactory = engines.Create,
            GpuEngines = () => Array.Empty<string>(),
            TempDir = Path.Combine(Path.GetTempPath(), "recbox-requeue-" + Guid.NewGuid().ToString("N")),
        });
        live.Start();
        live.Enqueue(new SpeechChunk(LiveSource.Speaker, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5), new float[4 * 16000]));
        var until = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < until && !live.Lines.Any(l => !l.IsNote && l.Text.Contains("hello from"))) await Task.Delay(100);
        var lines = (await live.StopAsync(TimeSpan.FromSeconds(2))).ToList();
        return (lines, live, engines);
    }

    [Fact]
    public async Task PieceCrashingFasterWhisperEveryTime_IsDecodedByWhisperCppVulkan_NotNotedLost()
    {
        var (lines, live, engines) = await Run(vulkanCrashFirst: 0);

        Assert.Contains(lines, l => !l.IsNote && l.Text.Contains("hello from Vulkan"));
        Assert.DoesNotContain(lines, l => l.IsNote && l.Text.Contains("could not transcribe"));
        Assert.Equal(LiveEngines.MaxFasterWhisperFailures, engines.Failures);
        Assert.False(live.Failed);
    }

    [Fact]
    public async Task FasterWhisperCrashesTwice_ThenVulkanCrashes_RestartsOnProcessor_NotStopped()
    {
        var (lines, live, _) = await Run(vulkanCrashFirst: 1);

        Assert.False(live.Failed);
        Assert.Contains(lines, l => !l.IsNote && l.Text.Contains("hello from Cpu"));
        Assert.DoesNotContain(lines, l => l.IsNote && l.Text.Contains("could not transcribe"));
    }
}
