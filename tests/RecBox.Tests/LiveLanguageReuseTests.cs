using RecBox.Core.Transcription;
using Xunit;

namespace RecBox.Tests;

/// <summary>1.3.4: a crashed piece decoded by the next engine, the "ご視聴" filler family (language reuse was dropped after the clip replays).</summary>
public class LiveLanguageReuseTests
{
    [Theory]
    [InlineData("ご視聴ください")]
    [InlineData("ご視聴ありがとうございました")]
    [InlineData("ご視聴いただきありがとうございました")]
    [InlineData("視聴ありがとうございました")]
    public void Filler_GoShichouFamily_NeverReachesLiveText(string text) => Assert.True(TranscriptFilter.IsNoise(text));

    // ---------------------------------------------------------------- the live transcriber with fake workers

    private sealed class Fake : ILiveWorker
    {
        public required string Name { get; init; }
        public bool Crash { get; init; }
        public List<LiveRequest> Requests { get; } = new();
        public string? Runtime { get; private set; }
        public string? Device => null;

        public Task StartAsync(TimeSpan timeout, CancellationToken ct)
        {
            Runtime = "Cpu";
            return Task.CompletedTask;
        }

        public Task<LiveReply> TranscribeAsync(LiveRequest request, TimeSpan timeout, CancellationToken ct)
        {
            lock (Requests) Requests.Add(request);
            if (Crash) throw new LiveWorkerCrashedException("boom-" + Name);
            var lang = request.Language is { } s && Languages.IsMixed(s) ? "vi" : request.Language;
            return Task.FromResult(new LiveReply
            {
                Id = request.Id, Ok = true, Language = lang,
                Segments = { new WorkerSegment { Start = 0.5, End = 3.5, Text = "xin chào từ " + Name + " số " + request.Id, AvgLogprob = -0.2f } },
            });
        }

        public void Dispose() { }
    }

    private static LiveTranscriber Live(Func<LiveWorkerConfig, ILiveWorker> factory, string language = "vi") => new(new LiveTranscriberOptions
    {
        Choice = new ModelChoice(WhisperModels.Get("base"), false, 1, "test"),
        Clock = () => TimeSpan.FromSeconds(1000),
        WorkerFactory = factory,
        GpuEngines = () => Array.Empty<string>(),
        Language = language,
        TempDir = Path.Combine(Path.GetTempPath(), "recbox-134-" + Guid.NewGuid().ToString("N")),
    });

    private static async Task WaitFor(LiveTranscriber live, Func<bool> done)
    {
        var until = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < until && !done()) await Task.Delay(50);
    }

    [Fact]
    public async Task WorkerCrash_PieceGoesBackToTheQueue_NextEngineDecodesIt_NoNote()
    {
        var made = new List<Fake>();
        var live = Live(c => { lock (made) { var f = new Fake { Name = "w" + (made.Count + 1), Crash = made.Count == 0 }; made.Add(f); return f; } });
        live.Start();
        live.Enqueue(new SpeechChunk(LiveSource.Speaker, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5), new float[4 * 16000]));
        await WaitFor(live, () => live.Lines.Any(l => l.Text.Contains("xin chào từ w2")));
        await live.StopAsync(TimeSpan.FromSeconds(1));

        Assert.Contains(live.Lines, l => l.Text.Contains("xin chào từ w2"));
        Assert.DoesNotContain(live.Lines, l => l.Text.Contains("boom"));
        Assert.Single(made[0].Requests);
        Assert.Single(made[1].Requests);
    }

    [Fact]
    public async Task WorkerCrash_PieceFailsOnTheNextEngineToo_NotedOnce()
    {
        var made = new List<Fake>();
        var live = Live(c => { lock (made) { var f = new Fake { Name = "w" + (made.Count + 1), Crash = made.Count < 2 }; made.Add(f); return f; } });
        live.Start();
        live.Enqueue(new SpeechChunk(LiveSource.Speaker, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5), new float[4 * 16000]));
        await WaitFor(live, () => live.Lines.Any(l => l.Text.Contains("boom-w2")));
        await live.StopAsync(TimeSpan.FromSeconds(1));

        Assert.DoesNotContain(live.Lines, l => l.Text.Contains("boom-w1"));
        Assert.Single(live.Lines, l => l.Text.Contains("boom-w2"));
    }

    [Fact]
    // the clip replays (2026-12-08) lost speech with every reuse variant: a mixed setting detects on every piece, as in 1.3.3
    public async Task MixedSetting_EveryPieceDetects_NoReuse()
    {
        var made = new List<Fake>();
        var live = Live(c => { lock (made) { var f = new Fake { Name = "w" + (made.Count + 1) }; made.Add(f); return f; } }, "vi,ja");
        live.Start();
        for (var i = 0; i < 4; i++)
        {
            var at = 1 + 5 * i;
            live.Enqueue(new SpeechChunk(LiveSource.Speaker, TimeSpan.FromSeconds(at), TimeSpan.FromSeconds(at + 4), new float[4 * 16000]));
            var want = i + 1;
            await WaitFor(live, () => { lock (made) return made.Count > 0 && made[0].Requests.Count >= want; });
        }
        await live.StopAsync(TimeSpan.FromSeconds(1));

        var langs = made[0].Requests.Select(r => r.Language).ToList();
        Assert.Equal(new[] { "vi,ja", "vi,ja", "vi,ja", "vi,ja" }, langs);
    }
}
