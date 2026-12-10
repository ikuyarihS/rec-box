using System.Text;
using RecBox.Core.Settings;
using RecBox.Core.Transcription;
using Whisper.net.Ggml;
using Xunit;

namespace RecBox.Tests;

/// <summary>
/// 1.3.3 live speed: the echo check before decode, the 4 s live cuts, the kit-format rolling file, catch-up that never
/// skips speech at any lag, and the quantized Large v3 Turbo for live text.
/// </summary>
public sealed class LiveSpeedTests
{
    private const long Gb = 1L << 30;

    /// <summary>Noise whose loudness changes every 20 ms frame (a speech-like envelope), deterministic per seed.</summary>
    private static float[] Voice(int samples, int seed, double lo, double hi)
    {
        var rng = new Random(seed);
        var x = new float[samples];
        for (var f = 0; f < samples / EchoGate.Frame; f++)
        {
            var a = lo + (hi - lo) * rng.NextDouble();
            for (var i = f * EchoGate.Frame; i < (f + 1) * EchoGate.Frame; i++) x[i] = (float)(a * (rng.NextDouble() * 2 - 1));
        }
        return x;
    }

    [Fact]
    public void EchoGate_SkipsAnEcho_KeepsTheOwnersSpeechOverRemoteAudio()
    {
        var d = EchoGate.DelaySamples;
        const int n = 2 * 16000; // a 2 s mic piece
        var speaker = Voice(d + n, 1, 0.02, 0.2);
        // the mic hears the speakers 0.2 s later and quieter: the remote voice again, skipped before decode
        var echo = new float[n];
        for (var i = 0; i < n; i++) echo[i] = 0.3f * speaker[d + i - 3200];
        Assert.True(EchoGate.IsEcho(echo, speaker, out var score), $"echo not found, score {score:0.00}");
        Assert.True(score >= EchoGate.MinCorrelation);

        // the owner talks while the remote side plays: his own loudness shape, a little echo under it, decoded
        var own = Voice(n, 2, 0.05, 0.4);
        var mixed = new float[n];
        for (var i = 0; i < n; i++) mixed[i] = own[i] + 0.05f * speaker[d + i - 3200];
        Assert.False(EchoGate.IsEcho(mixed, speaker, out score), $"owner's speech taken for echo, score {score:0.00}");

        // the owner talks while the system audio is silent: decoded
        Assert.False(EchoGate.IsEcho(own, new float[d + n], out _));
        // too little system audio to compare: never an echo
        Assert.False(EchoGate.IsEcho(echo, new float[10], out _));
    }

    [Fact]
    public void LiveCuts_AreTheKitPauseCut()
    {
        // the kit's live.py: --pause 0.45, --min-seg 2; the cap is 4 s (1.3.5, the kit's 8 s kept speech waiting)
        Assert.Equal(0.45, LiveCuts.Pause);
        Assert.Equal(2.0, LiveCuts.MinSeg);
        Assert.Equal(4.0, LiveCuts.MaxSeg);
        // 20 s of speech with no pause: the live segmenter cuts it into pieces of at most about 4 s
        var seg = new KitSegmenter(LiveSource.Mic, (_, count) => new[] { (0, count) })
        {
            Pause = LiveCuts.Pause, MinSeg = LiveCuts.MinSeg, MaxSeg = LiveCuts.MaxSeg,
        };
        var audio = Voice(20 * 16000, 3, 0.05, 0.3);
        var chunks = new List<SpeechChunk>();
        for (var i = 0; i < audio.Length; i += 1600) chunks.AddRange(seg.Push(audio.AsSpan(i, Math.Min(1600, audio.Length - i))));
        if (seg.Flush() is { } last) chunks.Add(last);
        // no pause anywhere: cut at the cap four times (the check runs every 0.3 s from 2 s, so at 4.1 s), the rest is the last piece
        Assert.Equal("4.1 4.1 4.1 4.1 3.6", string.Join(" ", chunks.Select(c => c.Seconds.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture))));
        Assert.All(chunks, c => Assert.True(c.Seconds <= LiveCuts.MaxSeg + 0.3, $"{c.Seconds:0.00} s piece"));
        Assert.True(chunks.Sum(c => c.Seconds) >= 18, "speech lost between pieces");
    }

    private static string CapCuts(Func<int, (int, int)[]> spans)
    {
        var seg = new KitSegmenter(LiveSource.Mic, (_, count) => spans(count))
        {
            Pause = LiveCuts.Pause, MinSeg = LiveCuts.MinSeg, MaxSeg = LiveCuts.MaxSeg,
        };
        var audio = Voice(7 * 16000, 3, 0.05, 0.3);
        var chunks = new List<SpeechChunk>();
        for (var i = 0; i < audio.Length; i += 1600) chunks.AddRange(seg.Push(audio.AsSpan(i, Math.Min(1600, audio.Length - i))));
        return chunks.Count == 0 ? "" : chunks[0].Seconds.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);
    }

    [Fact]
    public void KitSegmenter_AtTheCap_CutsAtTheLatestPauseWithinOneSecond_ElseAtTheCap()
    {
        const int R = 16000;
        // the only inner pause ended 1.8 s before the cap (2.0-2.3 s): too far back, cut at the cap (first check past 4 s: 4.1 s)
        Assert.Equal("4.10", CapCuts(n => n > (int)(2.3 * R) ? new[] { (0, 2 * R), ((int)(2.3 * R), n) } : new[] { (0, n) }));
        // an inner pause 3.4-3.6 s, within the last 1 s at the cap: cut there (+0.05 s)
        Assert.Equal("3.45", CapCuts(n => n > (int)(3.6 * R) ? new[] { (0, (int)(3.4 * R)), ((int)(3.6 * R), n) } : new[] { (0, n) }));
    }

    [Fact]
    public void KitTranscript_ExactLineFormat_AppendOnly_EchoTag()
    {
        var wall = new DateTime(2026, 12, 4, 14, 4, 52);
        LiveLine L(string speaker, string text, bool echo = false, bool note = false) =>
            new(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3), speaker, text, note, echo);
        Assert.Equal("[14:04:52] [Me] xin chào", KitTranscript.Format(L("You", "xin chào"), wall));
        Assert.Equal("[14:04:52] [Me?echo] hello there", KitTranscript.Format(L("You", " hello there ", echo: true), wall));
        Assert.Equal("[14:04:52] [Remote] one two", KitTranscript.Format(L("Others", "one\ntwo"), wall));

        var dir = Path.Combine(Path.GetTempPath(), "recbox-kit-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, KitTranscript.FileName);
            File.WriteAllText(path, "[14:00:00] [Remote] earlier line\n", new UTF8Encoding(false));
            var kit = new KitTranscript(path);
            Assert.True(kit.Append(L("Others", "first"), wall));
            Assert.False(kit.Append(L("Note", "a RecBox note", note: true), wall)); // notes are not kit lines
            Assert.True(kit.Append(L("You", "second", echo: true), wall.AddSeconds(3)));
            Assert.Equal(new[] { "[14:00:00] [Remote] earlier line", "[14:04:52] [Remote] first", "[14:04:55] [Me?echo] second" },
                File.ReadAllLines(path));
        }
        finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(59)]
    [InlineData(60)]
    [InlineData(72)]
    [InlineData(132)]
    [InlineData(600)]
    [InlineData(3600)]
    public void CatchUp_NeverSkips_AtAnyLag(double lag)
    {
        SpeechChunk C(double s, double e, LiveSource src = LiveSource.Mic) =>
            new(src, TimeSpan.FromSeconds(s), TimeSpan.FromSeconds(e), new float[(int)((e - s) * 16000)]);
        var pending = new List<SpeechChunk>();
        for (var t = 0.0; t < 120; t += 4) pending.Add(C(t, t + 3.5, (int)(t / 4) % 3 == 0 ? LiveSource.Speaker : LiveSource.Mic));
        var total = pending.Sum(c => c.Seconds);
        var now = TimeSpan.FromSeconds(pending.Max(c => c.End.TotalSeconds) + lag);
        double decoded = 0;
        var rounds = 0;
        while (pending.Count > 0 && rounds++ < 1000)
        {
            var (batch, skipped) = CatchUp.Take(pending, now);
            Assert.Empty(skipped);
            Assert.NotEmpty(batch);
            decoded += batch.Sum(c => c.Seconds);
        }
        Assert.Empty(pending);
        Assert.Equal(total, decoded, 3);
    }

    [Fact]
    public void LiveModel_IsTheQuantizedLargeV3Turbo_q5_0_AndTheTranscriptKeepsItsModel()
    {
        var rtx3060 = new HardwareProfile(16 * Gb, 8 * Gb, 14, 20, true,
            new GpuAdapter("NVIDIA GeForce RTX 3060 Laptop GPU", 0x10DE, 6 * Gb, 8 * Gb, false), true);
        var settings = new AppSettings { WhisperModel = "auto", UseGpu = true };
        var live = ModelPicker.Plan(settings, rtx3060, TranscriptionUse.Live, _ => true);
        Assert.Equal("large-v3-turbo", live.Model.Key);
        Assert.Equal(QuantizationType.Q5_0, live.Model.Quant); // q5_0 (574 MB), as before 1.3.3: the live model stays small on the 6 GB card
        Assert.True(live.Model.ApproxBytes < 600L * 1024 * 1024, $"{live.Model.ApproxBytes} bytes");
        Assert.True(live.Gpu);
        var file = ModelPicker.Plan(settings, rtx3060, TranscriptionUse.File, _ => true);
        Assert.Equal("large-v3-turbo", file.Model.Key);
    }
}
