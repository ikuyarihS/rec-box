using RecBox.Core;
using RecBox.Core.Transcription;
using Xunit;

namespace RecBox.Tests;

/// <summary>The transcript's progress line (1.3.6): percent done and about how long is left.</summary>
public sealed class TranscriptEtaTests
{
    [Fact]
    public void Left_ComesFromTheShareDoneSinceTheFirstCount()
    {
        // a resumed transcript: 25% was done before, 50% more took 2 min, so the last 25% takes about 1 min
        Assert.Equal(60, TranscriptEta.Left(0.25, 0.75, TimeSpan.FromMinutes(2))!.Value.TotalSeconds, 3);
        Assert.Null(TranscriptEta.Left(0, 0.01, TimeSpan.FromMinutes(1))); // too little done to tell
        Assert.Null(TranscriptEta.Left(0, 0.5, TimeSpan.FromSeconds(2)));  // too soon to tell
        Assert.Null(TranscriptEta.Left(0, 1, TimeSpan.FromMinutes(3)));    // done
    }

    [Fact]
    public void Left_IsNull_ForInputsThatAreNotNumbersOrDoNotFitATimeSpan()
    {
        Assert.Null(TranscriptEta.Left(double.NaN, 0.5, TimeSpan.FromMinutes(1)));
        Assert.Null(TranscriptEta.Left(0, double.NaN, TimeSpan.FromMinutes(1)));
        Assert.Null(TranscriptEta.Left(0, double.PositiveInfinity, TimeSpan.FromMinutes(1)));
        Assert.Null(TranscriptEta.Left(double.NegativeInfinity, 0.5, TimeSpan.FromMinutes(1)));
        Assert.Null(TranscriptEta.Left(0, 0.5, TimeSpan.MaxValue));             // the estimate does not fit a TimeSpan
        Assert.Null(TranscriptEta.Left(0, 0.021, TimeSpan.FromDays(10000000))); // huge elapsed, tiny share done
        // and the line under the bar never throws on them either
        Assert.Equal("0% done", TranscriptEta.Text(double.NaN, null));
        Assert.Equal("50% done", TranscriptEta.Text(0.5, TimeSpan.MaxValue));
    }

    [Fact]
    public void Text_FloorsPercentAndRoundsMinutesUp_InTheInterfaceLanguage()
    {
        Assert.Equal("41% done", TranscriptEta.Text(0.4166, null));
        Assert.Equal("29% done", TranscriptEta.Text(0.29, null)); // 28.999... in floating point
        Assert.Equal("75% done, under a minute left", TranscriptEta.Text(0.75, TimeSpan.FromSeconds(40)));
        Assert.Equal("50% done, about 7 min left", TranscriptEta.Text(0.5, TimeSpan.FromSeconds(361)));
        Assert.Equal("100% done", TranscriptEta.Text(1.3, null));
        Assert.Equal("Đã xong 50%, còn khoảng 7 phút", string.Format(Loc.Get("vi", "tx_percent_left"), 50, 7));
    }

    [Fact]
    public void Text_NeverSays100_BeforeAllIsDone()
    {
        Assert.Equal("99% done, under a minute left", TranscriptEta.Text(0.995, TimeSpan.FromSeconds(59)));
        Assert.Equal("99% done", TranscriptEta.Text(0.9999, null));
        Assert.Equal(99, TranscriptEta.Percent(0.995));
        Assert.Equal(100, TranscriptEta.Percent(1));
    }

    private static readonly DateTime T0 = new(2026, 12, 14, 10, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Progress_OneTrackTwoLanguages_StaysMovingUntilTheOnePartIsDone()
    {
        // one track under 10 min with vi+en checked: one part, the service reports 0 before it and 1 after it
        var p = new TranscriptProgress();
        Assert.False(p.Report(0, T0));
        Assert.False(p.HasPercent);   // a moving bar, never a frozen "0% done"
        Assert.Null(p.Text);
        Assert.True(p.Report(1, T0.AddMinutes(3)));
        Assert.True(p.HasPercent);
        Assert.Equal(100, p.Percent);
        Assert.Equal("100% done", p.Text);
    }

    [Fact]
    public void Progress_TwoTracks_MovesThroughTheFirstHalf_ThenCountsFromTheStart()
    {
        // two tracks: 0 when the first starts, 0.5 when the second starts
        var p = new TranscriptProgress();
        Assert.False(p.Report(0, T0));
        Assert.False(p.HasPercent);
        Assert.True(p.Report(0.5, T0.AddMinutes(4)));
        Assert.True(p.HasPercent);
        Assert.Equal(50, p.Percent);
        // the clock started at the 0 report: half took 4 min, so about 4 min left
        Assert.Equal(240, p.Left!.Value.TotalSeconds, 3);
        Assert.Equal("50% done, about 4 min left", p.Text);
    }

    [Fact]
    public void Progress_LongRecordingInParts_ShowsPercentFromTheFirstDonePart()
    {
        var p = new TranscriptProgress();
        Assert.False(p.Report(0.0 / 8, T0)); // before the first of 8 parts
        Assert.False(p.HasPercent);
        Assert.True(p.Report(1.0 / 8, T0.AddSeconds(30)));
        Assert.Equal(12, p.Percent);
        Assert.Equal("12% done, about 4 min left", p.Text); // 30 s per part, 7 parts left = 3.5 min
    }

    [Fact]
    public void Progress_ResumedTranscript_ShowsWhatWasAlreadyDoneAtOnce_AndIgnoresNonNumbers()
    {
        var p = new TranscriptProgress();
        Assert.False(p.Report(double.NaN, T0));
        Assert.False(p.HasPercent);
        Assert.True(p.Report(0.5, T0));   // 4 of 8 parts done in an earlier run
        Assert.Equal(50, p.Percent);
        Assert.Null(p.Left);              // nothing measured in this run yet
        Assert.Equal("50% done", p.Text);
        Assert.False(p.Report(double.PositiveInfinity, T0.AddSeconds(10)));
        Assert.Equal(50, p.Percent);
    }
}
