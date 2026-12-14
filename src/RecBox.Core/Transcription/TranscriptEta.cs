namespace RecBox.Core.Transcription;

/// <summary>
/// The transcript's progress line: the share done and, once it can be told, about how long is left. The time left
/// comes from the share done since the first count and the time that took (a resumed transcript starts past 0).
/// </summary>
public static class TranscriptEta
{
    /// <summary>
    /// Time left, or null while too early to tell (under 2% or under 5 s since the first count), when done, or when an
    /// input is not a finite number or the estimate does not fit a time span (no estimate beats a wrong one).
    /// </summary>
    public static TimeSpan? Left(double first, double now, TimeSpan elapsed)
    {
        if (!double.IsFinite(first) || !double.IsFinite(now)) return null;
        var done = now - first;
        if (done < 0.02 || elapsed < TimeSpan.FromSeconds(5) || now >= 1) return null;
        var ticks = elapsed.Ticks * ((1 - now) / done);
        if (!double.IsFinite(ticks) || ticks < 0 || ticks >= TimeSpan.MaxValue.Ticks) return null;
        return TimeSpan.FromTicks((long)ticks);
    }

    /// <summary>
    /// The percent shown: whole percent, rounded down, so 100 only when all is done (99.5% done shows 99). A value that
    /// is not a finite number counts as 0.
    /// </summary>
    public static int Percent(double fraction)
    {
        if (!double.IsFinite(fraction)) return 0;
        // the small allowance keeps 0.29 (28.999... in floating point) at 29
        return (int)Math.Floor(Math.Clamp(fraction, 0, 1) * 100 + 1e-9);
    }

    /// <summary>"41% done", "41% done, under a minute left" or "41% done, about 6 min left" (whole minutes, rounded up).</summary>
    public static string Text(double fraction, TimeSpan? left)
    {
        var percent = Percent(fraction);
        if (left is not { } l || l < TimeSpan.Zero || percent >= 100 || l.TotalMinutes >= int.MaxValue) return Loc.F("tx_percent", percent);
        return l.TotalSeconds < 60
            ? Loc.F("tx_percent_soon", percent)
            : Loc.F("tx_percent_left", percent, (int)Math.Ceiling(l.TotalMinutes));
    }
}

/// <summary>
/// What the transcript's progress bar shows, from the share-done reports of <see cref="TranscriptionService"/>. The bar
/// stays a moving (indeterminate) bar until a real share above 0 is known: a report of 0 (nothing done yet, sent before
/// the first part or track starts) only marks when the count began. Then it shows the percent, and the time left once
/// it can be told.
/// </summary>
public sealed class TranscriptProgress
{
    private double? _first;
    private DateTime _since;

    /// <summary>False while nothing is counted yet (the bar moves without a percent).</summary>
    public bool HasPercent { get; private set; }

    /// <summary>The share done, 0 to 1 (0 until <see cref="HasPercent"/>).</summary>
    public double Fraction { get; private set; }

    /// <summary>The time left, null while too early to tell.</summary>
    public TimeSpan? Left { get; private set; }

    /// <summary>The whole percent the bar shows (rounded down).</summary>
    public int Percent => TranscriptEta.Percent(Fraction);

    /// <summary>The line under the bar, null while there is no percent yet.</summary>
    public string? Text => HasPercent ? TranscriptEta.Text(Fraction, Left) : null;

    /// <summary>Takes one report; a value that is not a finite number is ignored. Returns true when what is shown changed.</summary>
    public bool Report(double fraction, DateTime now)
    {
        if (!double.IsFinite(fraction)) return false;
        var f = Math.Clamp(fraction, 0, 1);
        if (_first is null)
        {
            _first = f;
            _since = now;
        }
        if (f <= 0) return false;
        HasPercent = true;
        Fraction = Math.Max(Fraction, f);
        Left = TranscriptEta.Left(_first.Value, Fraction, now - _since);
        return true;
    }
}
