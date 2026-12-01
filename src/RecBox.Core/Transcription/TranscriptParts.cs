using System.Text.Json;
using NAudio.Wave;

namespace RecBox.Core.Transcription;

/// <summary>
/// The full transcript of a long recording (or of a mixed language set) runs in parts with a checkpoint beside the
/// recording, so a transcript stopped by closing RecBox resumes from the last finished part, never from zero (the
/// 72-minute meeting of 2026-12-01 was lost near its end). A mixed set ("vi,ja") splits each part into 30 s windows,
/// each decoded once per language of the set; <see cref="LanguagePick"/> keeps the decode with the higher avg_logprob.
/// </summary>
public static class TranscriptParts
{
    public const double PartSeconds = 600;
    public const double WindowSeconds = 30;
    /// <summary>A last part or window shorter than this joins the one before it.</summary>
    public const double MinTailSeconds = 2;

    /// <param name="Seconds">0 = length unknown: the whole track in one piece.</param>
    public sealed record Part(int Track, int Index, double Start, double Seconds);

    /// <summary>Length of a WAV in seconds, 0 when it cannot be read.</summary>
    public static double Seconds(string wav)
    {
        try
        {
            using var r = new WaveFileReader(wav);
            return r.TotalTime.TotalSeconds;
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>The languages each window is decoded in for a mixed set ("vi,ja", "vi+en"), else null.</summary>
    public static IReadOnlyList<string>? MixedSet(string? spec)
    {
        if (!Languages.IsMixed(spec)) return null;
        var set = LanguageCatalog.FromSpec(spec);
        return set.Count >= 2 ? set : null;
    }

    /// <summary>The parts to run, or null: one run as before 1.3.1 (no track longer than a part and no mixed set).</summary>
    public static List<Part>? Plan(IReadOnlyList<double> trackSeconds, string? spec, double partSeconds = PartSeconds)
    {
        var mixed = MixedSet(spec) is not null;
        if (!mixed && trackSeconds.All(s => s <= partSeconds)) return null;
        var parts = new List<Part>();
        for (var t = 0; t < trackSeconds.Count; t++)
        {
            var k = 0;
            foreach (var (start, seconds) in Split(trackSeconds[t], partSeconds))
                parts.Add(new Part(t, k++, start, seconds));
        }
        return parts;
    }

    /// <summary>The 30 s windows of a part (relative to its start); one (0, 0) window when the length is unknown.</summary>
    public static List<(double Start, double Seconds)> Windows(Part p, double window = WindowSeconds) => Split(p.Seconds, window);

    private static List<(double Start, double Seconds)> Split(double length, double size)
    {
        var list = new List<(double Start, double Seconds)>();
        if (length <= 0 || size <= 0)
        {
            list.Add((0, Math.Max(0, length)));
            return list;
        }
        for (var s = 0.0; s < length - 1e-6; s += size) list.Add((s, Math.Min(size, length - s)));
        if (list.Count > 1 && list[^1].Seconds < MinTailSeconds)
        {
            var tail = list[^1];
            list.RemoveAt(list.Count - 1);
            list[^1] = (list[^1].Start, list[^1].Seconds + tail.Seconds);
        }
        return list;
    }

    /// <summary>Writes start..start+seconds of a WAV (same format) to path; seconds 0 = to the end.</summary>
    public static void Cut(string wav, double start, double seconds, string path)
    {
        using var r = new WaveFileReader(wav);
        var f = r.WaveFormat;
        var from = Math.Min(r.Length, (long)(start * f.AverageBytesPerSecond) / f.BlockAlign * f.BlockAlign);
        var left = seconds <= 0 ? r.Length - from
            : Math.Min(r.Length - from, (long)(seconds * f.AverageBytesPerSecond) / f.BlockAlign * f.BlockAlign);
        r.Position = from;
        using var w = new WaveFileWriter(path, f);
        var buf = new byte[1 << 16];
        while (left > 0)
        {
            var n = r.Read(buf, 0, (int)Math.Min(buf.Length, left));
            if (n <= 0) break;
            w.Write(buf, 0, n);
            left -= n;
        }
    }
}

/// <summary>transcript.checkpoint.json beside a recording: the parts of its full transcript already decoded.</summary>
public sealed class TranscriptCheckpoint
{
    public const string FileName = "transcript.checkpoint.json";

    public string Model { get; set; } = "";
    public string Language { get; set; } = "";
    public int Tracks { get; set; }
    public double PartSeconds { get; set; }
    /// <summary>Auto: the language the first part detected, kept for the rest.</summary>
    public string? Detected { get; set; }
    public string? Runtime { get; set; }
    public string? Device { get; set; }
    /// <summary>Segments (recording time) of each finished part, by <see cref="Key"/>.</summary>
    public Dictionary<string, List<WorkerSegment>> Done { get; set; } = new();
    /// <summary>Mixed set: the language kept for each window ("track:part:window").</summary>
    public Dictionary<string, string> Picked { get; set; } = new();

    public static string Key(int track, int index) => $"{track}:{index}";

    /// <summary>The checkpoint of the same model, language, tracks and part length, else null (a new run starts).</summary>
    public static TranscriptCheckpoint? Load(string dir, string model, string language, int tracks, double partSeconds)
    {
        var p = Path.Combine(dir, FileName);
        try
        {
            if (!File.Exists(p)) return null;
            var c = JsonSerializer.Deserialize<TranscriptCheckpoint>(File.ReadAllText(p));
            if (c is null || c.Model != model || c.Language != language || c.Tracks != tracks || Math.Abs(c.PartSeconds - partSeconds) > 0.001)
            {
                Log.Info($"transcript checkpoint {p} is for another model, language or track set: starting over");
                return null;
            }
            return c;
        }
        catch (Exception ex)
        {
            Log.Warn($"transcript checkpoint {p} not read: {ex.Message}");
            return null;
        }
    }

    public void Save(string dir)
    {
        var p = Path.Combine(dir, FileName);
        var tmp = p + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this));
        File.Move(tmp, p, overwrite: true);
    }

    public static void Delete(string dir)
    {
        try { File.Delete(Path.Combine(dir, FileName)); } catch { }
    }
}
