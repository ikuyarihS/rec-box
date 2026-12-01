using RecBox.Core;
using RecBox.Core.Settings;
using RecBox.Core.Transcription;
using Xunit;

namespace RecBox.Tests;

/// <summary>1.3.1: the 2026-12-01 meeting's lost transcript (CPU baseline on 72 min), the silent speaker track, the coach note language.</summary>
public sealed class Fix131Tests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "recbox-fix131-" + Guid.NewGuid().ToString("N"));

    public Fix131Tests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    private static readonly HardwareProfile Rtx = new(16L << 30, 8L << 30, 6, 12, true,
        new GpuAdapter("NVIDIA GeForce RTX 3060", 0x10DE, 12L << 30, 8L << 30, false), true);

    [Fact]
    public void LongRecording_StaysOnTheCard_NoCpuBaselinePass()
    {
        var s = new AppSettings { UseGpu = true, WhisperModel = "auto", Speeds = { ["gpu:large-v3-turbo"] = 20 } };
        var longRun = ModelPicker.Plan(s, Rtx, TranscriptionUse.File, _ => true, audioSeconds: 72 * 60);
        Assert.True(longRun.Gpu, longRun.Reason);
        Assert.DoesNotContain("measuring it once", longRun.Reason);
        var shortRun = ModelPicker.Plan(s, Rtx, TranscriptionUse.File, _ => true, audioSeconds: 5 * 60);
        Assert.False(shortRun.Gpu, shortRun.Reason); // the baseline still gets measured, on a short recording
    }

    [Fact]
    public void UnknownLength_StaysOnTheCard_ManifestLengthIsUsed()
    {
        Assert.False(GpuSpeed.BaselineFits(0));
        var s = new AppSettings { UseGpu = true, WhisperModel = "auto", Speeds = { ["gpu:large-v3-turbo"] = 20 } };
        var unknown = ModelPicker.Plan(s, Rtx, TranscriptionUse.File, _ => true, audioSeconds: 0);
        Assert.True(unknown.Gpu, unknown.Reason);
        var m = new RecBox.Core.Session.SessionManifest { DurationSeconds = 72 * 60 };
        Assert.Equal(72 * 60, TranscriptionService.AudioSeconds(_dir, m));
    }

    [Fact]
    public void LanguagePicker_SetsSearchAndMigration()
    {
        Assert.Equal(Languages.Auto, LanguageCatalog.ToSpec(Array.Empty<string>()));
        Assert.Equal("vi", LanguageCatalog.ToSpec(new[] { "vi" }));
        Assert.Equal("vi,ja", LanguageCatalog.ToSpec(new[] { "vi", "ja" }));
        Assert.Equal(new[] { "vi", "en" }, LanguageCatalog.FromSpec("vi+en"));
        Assert.Empty(LanguageCatalog.FromSpec(Languages.Auto));
        var vi = LanguageCatalog.All.Single(e => e.Code == "vi");
        Assert.True(LanguageCatalog.Matches(vi, "tieng viet"));
        Assert.True(LanguageCatalog.Matches(vi, "Việt"));
        Assert.True(LanguageCatalog.Matches(vi, "vietnamese"));
        Assert.False(LanguageCatalog.Matches(vi, "japan"));
        Assert.True(LanguageCatalog.All.Count >= 99);
        Assert.Equal(LanguageCatalog.All.Count, LanguageCatalog.All.Select(e => e.Code).Distinct().Count());
        var old = new AppSettings { Language = "vi+en" };
        old.Migrate();
        Assert.Equal("vi,en", old.Language);
        Assert.Equal(2, TranscriptParts.MixedSet("vi,ja")!.Count);
        Assert.Null(TranscriptParts.Plan(new[] { 300.0 }, "vi"));
        Assert.Equal(8, TranscriptParts.Plan(new[] { 72 * 60.0 }, "vi")!.Count);
    }

    private string Wav(string name, Func<int, float> sample)
    {
        var p = Path.Combine(_dir, name);
        using (var w = new NAudio.Wave.WaveFileWriter(p, NAudio.Wave.WaveFormat.CreateIeeeFloatWaveFormat(16000, 1)))
            for (var i = 0; i < 32000; i++) w.WriteSample(sample(i));
        return p;
    }

    [Fact]
    public void SilentTrack_IsFound_SpeechIsNot()
    {
        Assert.True(TrackLevel.FileIsSilent(Wav("speaker.wav", _ => 0f)));
        Assert.False(TrackLevel.FileIsSilent(Wav("mic.wav", i => i > 30000 ? 0.1f * MathF.Sin(i * 0.2f) : 0f)));
        Assert.False(TrackLevel.FileIsSilent(Path.Combine(_dir, "missing.wav")));
    }

    [Fact]
    public void CoachNotes_DefaultToVietnamese_WithTheVietnameseInterface_AChoiceIsKept()
    {
        var vi = new AppSettings { UiLanguage = "vi" };
        vi.Migrate();
        Assert.Equal("vi", vi.Coach.OutputLanguage);
        var chosen = new AppSettings { UiLanguage = "vi" };
        chosen.Coach.OutputLanguage = "same";
        chosen.Coach.OutputLanguageChosen = true;
        chosen.Migrate();
        Assert.Equal("same", chosen.Coach.OutputLanguage);
        var en = new AppSettings { UiLanguage = "en" };
        en.Migrate();
        Assert.Equal("same", en.Coach.OutputLanguage);
    }

    [Fact]
    public void MixedDecode_SureFirstLanguageSkipsTheOthers()
    {
        static WorkerSegment Seg(double a, double b, string t, float lp) => new() { Start = a, End = b, Text = t, AvgLogprob = lp };
        // most windows so far went to ja: ja is decoded first; ties keep the checked order
        Assert.Equal(new[] { "ja", "vi" }, LanguagePick.Order(new[] { "vi", "ja" }, new[] { "ja", "ja", "vi" }));
        Assert.Equal(new[] { "vi", "ja" }, LanguagePick.Order(new[] { "vi", "ja" }, Array.Empty<string>()));
        // a confident decode covering the window is sure; a weak one and one with uncovered speech time are not
        Assert.True(LanguagePick.Sure(new LanguagePick.Candidate("ja", new[] { Seg(0, 29, "今日は再試行の件を確認します", -0.2f) }, 30)));
        Assert.False(LanguagePick.Sure(new LanguagePick.Candidate("ja", new[] { Seg(0, 29, "今日は再試行の件を確認します", -0.9f) }, 30)));
        Assert.False(LanguagePick.Sure(new LanguagePick.Candidate("ja", new[] { Seg(0, 5, "今日は再試行の件を確認します", -0.2f) }, 30)));
        // nothing decoded: the other languages are tried
        Assert.False(LanguagePick.Sure(new LanguagePick.Candidate("ja", Array.Empty<WorkerSegment>(), 30)));
    }
}
