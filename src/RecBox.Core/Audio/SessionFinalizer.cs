using System.Reflection;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using RecBox.Core.Session;
using RecBox.Core.Settings;

namespace RecBox.Core.Audio;

/// <summary>
/// Turns a stopped session's segment files into the final folder:
/// mic.opus / speaker.opus (full quality, mono: Opus 64 kbps at 48 kHz, or FLAC 16-bit at the capture rate with
/// <see cref="AppSettings.LosslessTracks"/>), *_16k.wav (16 kHz mono 16-bit, what the transcript reads: kept with
/// <see cref="AppSettings.KeepSpeechCopies"/>, else written only for the transcript and removed once it is done),
/// optional mixed.opus / mixed.flac, and session.json describing all of it.
/// The 16 kHz copies are made from a 16-bit 48 kHz stereo WAV exactly as before 1.3.8 (byte for byte), and only then is
/// that WAV encoded and removed, so the transcript of a session does not change. session.json is written before the
/// encoding starts (listing the WAVs) and again after it, so a folder is never left without one by a crash or a forced
/// restart while it encodes.
/// </summary>
public static class SessionFinalizer
{
    public const int SpeechRate = 16000;
    private const int MixRate = 48000;
    private const string MixedWav = "mixed.wav";
    /// <summary>What session.json says about a WAV track.</summary>
    public const string WavCodec = "pcm 16-bit";

    public static string AppVersion =>
        Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?.Split('+')[0]
        ?? typeof(SessionFinalizer).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

    /// <summary>The folders this process is saving right now: their *.opus.tmp / *.flac.tmp are files being written.</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> Saving = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Removes the *.opus.tmp / *.flac.tmp files an encode cut short (a crash or a forced restart while saving) leaves
    /// in a recording folder. A folder that this or another RecBox process is saving (see <see cref="IsBeingSaved"/>) is
    /// left alone, so an encode in progress is never touched. Never throws. Returns the names removed.
    /// </summary>
    public static IReadOnlyList<string> RemoveStrayTemp(string dir)
    {
        var removed = new List<string>();
        try
        {
            if (!System.IO.Directory.Exists(dir) || IsBeingSaved(dir)) return removed;
            foreach (var f in System.IO.Directory.EnumerateFiles(dir, "*.opus.tmp").Concat(System.IO.Directory.EnumerateFiles(dir, "*.flac.tmp")).ToList())
            {
                try
                {
                    File.Delete(f);
                    removed.Add(Path.GetFileName(f));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Log.Warn($"stray {Path.GetFileName(f)} in {dir} not removed ({ex.Message})");
                }
            }
            if (removed.Count > 0) Log.Info($"removed unfinished encoder files in {dir}: {string.Join(", ", removed)}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"unfinished encoder files not looked for in {dir}: {ex.Message}");
        }
        return removed;
    }

    /// <summary>The warning session.json carries while the tracks are being encoded (gone once the save completes).</summary>
    public const string EncodingCutShortWarning =
        "the save was cut short while the tracks were being compressed: the WAV files are complete and are the recording";

    /// <summary>The warning session.json carries while the WAVs are being removed after the encoding (gone once the save completes).</summary>
    public const string EncodedCutShortWarning =
        "the save was cut short after the tracks were compressed: a WAV listed beside its compressed track holds the same audio and can be deleted";

    public static SessionManifest Finalize(RecordingSession session, IProgress<string>? progress = null)
    {
        var key = Path.GetFullPath(session.Directory);
        RemoveStrayTemp(key);
        Saving[key] = 0;
        var marker = HoldSavingMarker(key);
        try
        {
            return FinalizeCore(session, progress);
        }
        finally
        {
            marker?.Dispose();
            Saving.TryRemove(key, out _);
        }
    }

    /// <summary>
    /// The marker a save holds open in its folder (no sharing, deleted on close). The OS closes it when the process dies,
    /// so a crash never leaves a live marker, and another RecBox process sees the folder as busy while the save runs.
    /// </summary>
    public const string SavingMarkerName = "saving.lock";

    private static FileStream? HoldSavingMarker(string dir)
    {
        // another process may hold a crash-left marker for its instant exclusive check (IsBeingSaved): retry past it
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return new FileStream(Path.Combine(dir, SavingMarkerName), FileMode.Create, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt < 20)
                {
                    Thread.Sleep(25);
                    continue;
                }
                Log.Warn($"{SavingMarkerName} not held in {dir} ({ex.Message})");
                return null;
            }
        }
    }

    /// <summary>
    /// True while this process or another RecBox process is saving <paramref name="dir"/>: its stray .tmp files must not
    /// be removed and its interim "interrupted" transcript must not be resumed yet. A marker left by a crash opens fine,
    /// is removed here, and does not count.
    /// </summary>
    public static bool IsBeingSaved(string dir)
    {
        try
        {
            if (Saving.ContainsKey(Path.GetFullPath(dir))) return true;
            var marker = Path.Combine(dir, SavingMarkerName);
            if (!File.Exists(marker)) return false;
            try
            {
                using (new FileStream(marker, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
            }
            catch (IOException)
            {
                return true; // held open by a save in progress
            }
            try { File.Delete(marker); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private static SessionManifest FinalizeCore(RecordingSession session, IProgress<string>? progress)
    {
        var dir = session.Directory;
        var settings = session.Settings;
        var m = new SessionManifest
        {
            AppVersion = AppVersion,
            Id = session.Id,
            StartedLocal = session.StartedLocal,
            StartedUtc = session.StartedUtc,
            EndedUtc = session.EndedUtc,
            DurationSeconds = Math.Round(session.DurationSeconds, 3),
            Transcript = new TranscriptInfo { Status = settings.TranscribeEnabled ? "pending" : "off" },
        };
        m.Warnings.AddRange(session.Warnings);

        // the 16 kHz copies: kept when asked for, else only as the transcript's input (removed once it is done)
        var keepCopies = settings.KeepSpeechCopies;
        var speechCopies = keepCopies || settings.TranscribeEnabled;
        foreach (var rec in session.Recorders)
        {
            progress?.Report(rec.Kind == SourceKind.Mic ? Loc.T("save_mic_track") : Loc.T("save_speaker_track"));
            try
            {
                var track = BuildTrack(dir, rec, session.DurationSeconds, speechCopies);
                m.Sources.Add(track);
                RemoveParts(dir, rec.Segments);
            }
            catch (Exception ex)
            {
                Log.Error($"{rec.KindName}: merging segments failed, part files kept", ex);
                m.Warnings.Add($"{rec.KindName}: could not merge segments ({ex.Message}); raw part files kept in the folder");
            }
        }

        var cleaned = settings.CleanSpeechCopies ? SpeechProcessor.NewInfo() : null;

        var mixWanted = settings.SaveMixed && m.Sources.Count == 2;
        if (mixWanted)
        {
            progress?.Report(Loc.T("save_mixed_track"));
            try
            {
                // the mixed track itself is encoded below, beside the two tracks (one core each); mixed_16k.wav is no
                // transcript input, so it is written only when the speech copies are kept
                if (keepCopies && m.Sources.All(s => s.SpeechFile is not null))
                {
                    // from the plain 16 kHz copies, so this runs before mic_16k.wav is cleaned in place
                    WriteMixedSpeech(m, dir, cleaned);
                    m.MixedSpeechFile = "mixed_16k.wav";
                }
            }
            catch (Exception ex)
            {
                Log.Error("mixing failed", ex);
                m.Warnings.Add($"mixed track not written ({ex.Message})");
            }
        }

        if (cleaned is not null && m.Sources.FirstOrDefault(s => s.Kind == "mic") is { SpeechFile: { } micSpeech })
        {
            progress?.Report(Loc.T("save_cleaning"));
            var path = Path.Combine(dir, micSpeech);
            Note(m, cleaned, SpeechProcessor.Normalize(path, path));
        }
        if (cleaned?.Files.Count > 0) m.SpeechProcessing = cleaned;

        m.SpeechCopiesTemporary = !keepCopies && m.Sources.Any(s => s.SpeechFile is not null);

        // last: the 16 kHz copies above read the 16-bit WAVs, which only now become Opus (or FLAC). The two tracks and
        // the mix (read from the same WAVs) encode in parallel; the WAVs go only once all three are done.
        var format = TrackFormat.For(settings.LosslessTracks);
        var leftovers = new Dictionary<string, string>();
        if (m.Sources.Count > 0)
        {
            // first a complete session.json listing the WAVs and the 16 kHz copies: a crash or forced restart while
            // encoding leaves a folder the app lists, opens and transcribes (a transcript it was going to make resumes
            // at the next start), and the stray .tmp files are removed when the folder is opened
            SaveInterim(m, dir, EncodingCutShortWarning, leftovers, Array.Empty<string>());

            progress?.Report(Loc.T("save_compressing"));
            var encoded = new System.Collections.Concurrent.ConcurrentBag<SourceTrack>();
            var jobs = m.Sources.Select(s => (Action)(() => { if (Compress(m, dir, s, format)) encoded.Add(s); })).ToList();
            if (mixWanted)
                jobs.Add(() =>
                {
                    try
                    {
                        m.MixedFile = WriteMixed(m, dir, format);
                    }
                    catch (Exception ex)
                    {
                        Log.Error("mixing failed", ex);
                        lock (m.Warnings) m.Warnings.Add($"mixed track not written ({ex.Message})");
                    }
                });
            Parallel.Invoke(jobs.ToArray());

            // the swap: a WAV goes only once a session.json that no longer names it is on disk (the encoded file is the
            // track there, the WAVs not yet removed listed beside it). When that write fails, the WAV stays and is
            // listed: the session.json on disk is then still one whose every track and listed file is in the folder.
            // A crash at any point leaves such a session.json.
            var swaps = m.Sources.Where(encoded.Contains).Select(s => (Source: s, Wav: s.File, Bytes: new FileInfo(Path.Combine(dir, s.File)).Length)).ToList();
            foreach (var (s, _, _) in swaps) PointAtEncoded(s, format);
            var pending = swaps.Select(x => x.Wav).ToList();
            foreach (var (s, wav, bytes) in swaps)
            {
                // held open (a player, a virus scan): it stays listed, so it is never in the folder without its entry
                if (WaitUntilFree(Path.Combine(dir, wav)) is { } busy)
                {
                    leftovers[wav] = KeepEncodedWav(m, s, wav, $"{wav} could not be removed after it was encoded to {s.File} ({busy.Message}); it holds the same audio and can be deleted", "it could not be removed (in use)");
                    pending.Remove(wav);
                    continue;
                }
                pending.Remove(wav);
                if (!SaveInterim(m, dir, EncodedCutShortWarning, leftovers, pending))
                {
                    leftovers[wav] = KeepEncodedWav(m, s, wav, $"{wav} was kept after it was encoded to {s.File} (session.json could not be updated); it holds the same audio and can be deleted", "kept, session.json could not be updated");
                    continue;
                }
                if (RemoveEncodedWav(m, dir, s, wav, bytes) is { } why)
                {
                    leftovers[wav] = why;
                    // listed again (it is still there); if this write fails too, the WAV is only an extra copy nothing names
                    if (pending.Count > 0) SaveInterim(m, dir, EncodedCutShortWarning, leftovers, pending);
                }
            }
        }

        DescribeFiles(m, leftovers);
        SaveWithRetry(m, dir);
        Checkpoint?.Invoke("saved", dir);
        Log.Info($"session {m.Id} saved: {string.Join(", ", m.Files.Select(f => f.Name))}");
        return m;
    }

    /// <summary>
    /// Test hook: called after every step of the save that changes the folder (a session.json write, a WAV removed),
    /// with the step and the folder. A probe copies the folder there: what a crash at that instant leaves.
    /// </summary>
    internal static Action<string, string>? Checkpoint;

    /// <summary>session.json written, a few tries when something holds it (a sync client, a virus scan); throws the last failure.</summary>
    private static void SaveWithRetry(SessionManifest m, string dir)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                m.Save(dir);
                return;
            }
            catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && attempt < SwapRetryMs.Length)
            {
                Thread.Sleep(SwapRetryMs[attempt]);
            }
            catch
            {
                // the half-written copy goes; the session.json on disk is the last one written
                try { File.Delete(Path.Combine(dir, SessionManifest.FileName + ".tmp")); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                throw;
            }
        }
    }

    /// <summary>A WAV that stays beside its encoded track: the warning says why; the return is its file list reason.</summary>
    private static string KeepEncodedWav(SessionManifest m, SourceTrack s, string wavName, string warning, string entry)
    {
        Log.Info($"{s.Kind}: {wavName} kept beside {s.File}: {entry}");
        lock (m.Warnings) m.Warnings.Add(warning);
        return entry;
    }

    /// <summary>
    /// Null once nothing else has <paramref name="path"/> open (a few tries); else the last failure. Checked before
    /// session.json stops naming a WAV, so a WAV something holds never sits in the folder without its entry.
    /// </summary>
    private static Exception? WaitUntilFree(string path)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None)) { }
                return null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt >= SwapRetryMs.Length) return ex;
                Thread.Sleep(SwapRetryMs[attempt]);
            }
        }
    }

    private static SourceTrack BuildTrack(string dir, SourceRecorder rec, double sessionSeconds, bool speechCopy)
    {
        var segs = rec.Segments.Where(s => File.Exists(Path.Combine(dir, s.File))).OrderBy(s => s.StartSeconds).ToList();
        if (segs.Count == 0) throw new InvalidOperationException("no segment files");

        var rate = segs[0].SampleRate;
        var channels = Math.Min(2, segs[0].Channels);
        var silenceFmt = WaveFormat.CreateIeeeFloatWaveFormat(rate, channels);
        var readers = new List<WaveFileReader>();
        try
        {
            var parts = new List<ISampleProvider>();
            double cursor = 0;
            foreach (var seg in segs)
            {
                var gap = seg.StartSeconds - cursor;
                if (gap > 0.001) parts.Add(new SilenceSampleProvider(silenceFmt, gap));
                var reader = new WaveFileReader(Path.Combine(dir, seg.File));
                readers.Add(reader);
                var real = reader.TotalTime.TotalSeconds;
                seg.DurationSeconds = Math.Round(real, 3);
                parts.Add(Pipe.Shape(reader.ToSampleProvider(), rate, channels));
                cursor = Math.Max(cursor, seg.StartSeconds) + real;
            }
            var tail = sessionSeconds - cursor;
            if (tail > 0.001) parts.Add(new SilenceSampleProvider(silenceFmt, tail));

            var file = $"{rec.KindName}.wav";
            WaveFileWriter.CreateWaveFile16(Path.Combine(dir, file), new ConcatenatingSampleProvider(parts));

            var track = new SourceTrack
            {
                Kind = rec.KindName,
                Label = rec.Kind == SourceKind.Mic ? "You (microphone)" : "Others (system audio)",
                File = file,
                SampleRate = rate,
                Channels = channels,
                Codec = WavCodec,
                Segments = segs,
            };
            foreach (var r in readers) r.Dispose();
            readers.Clear();

            using (var check = new WaveFileReader(Path.Combine(dir, file)))
                track.DurationSeconds = Math.Round(check.TotalTime.TotalSeconds, 3);

            if (speechCopy)
            {
                track.SpeechFile = $"{rec.KindName}_16k.wav";
                using var src = new WaveFileReader(Path.Combine(dir, file));
                WaveFileWriter.CreateWaveFile16(Path.Combine(dir, track.SpeechFile), new SoftLimiter(Pipe.Shape(src.ToSampleProvider(), SpeechRate, 1)));
            }
            return track;
        }
        finally
        {
            foreach (var r in readers) r.Dispose();
        }
    }

    /// <summary>Writes a 16 kHz mono 16-bit copy of a WAV or Opus track (what Whisper and most ASR expect).</summary>
    public static void WriteSpeechCopy(string source, string target)
    {
        using var src = AudioFiles.Open(source);
        WaveFileWriter.CreateWaveFile16(target, new SoftLimiter(Pipe.Shape(src, SpeechRate, 1)));
    }

    private static void Mix(IEnumerable<string> files, string target, int rate, int channels)
    {
        var readers = files.Select(f => new WaveFileReader(f)).ToList();
        try
        {
            // the sum of two loud sources passes full scale (eval I9: 60 clipped samples in mixed.wav): peaks are limited
            var mixer = new MixingSampleProvider(readers.Select(r => Pipe.Shape(r.ToSampleProvider(), rate, channels)));
            WaveFileWriter.CreateWaveFile16(target, new SoftLimiter(mixer));
        }
        finally
        {
            foreach (var r in readers) r.Dispose();
        }
    }

    /// <summary>The mixed track: mono, encoded straight from the two WAVs (no 48 kHz WAV in between); a 16-bit stereo WAV if that fails.</summary>
    private static string WriteMixed(SessionManifest m, string dir, TrackFormat format)
    {
        var sources = m.Sources.Select(s => Path.Combine(dir, s.File)).ToList();
        if (sources.All(IsEmptyWav))
        {
            // no sample to encode: an empty FLAC (STREAMINFO only) is not read by every decoder, an empty WAV is
            Mix(sources, Path.Combine(dir, MixedWav), MixRate, 2);
            return MixedWav;
        }
        var name = "mixed" + format.Extension;
        var readers = sources.Select(f => new WaveFileReader(f)).ToList();
        try
        {
            var mixer = new MixingSampleProvider(readers.Select(r => Pipe.Shape(r.ToSampleProvider(), MixRate, 1)));
            format.Write(Path.Combine(dir, name), new SoftLimiter(mixer));
            return name;
        }
        catch (Exception ex)
        {
            Log.Error($"mixed track: {name} could not be encoded, writing the WAV", ex);
            lock (m.Warnings) m.Warnings.Add($"{name} could not be encoded ({ex.Message}); {MixedWav} written instead");
        }
        finally
        {
            foreach (var r in readers) r.Dispose();
        }
        Mix(sources, Path.Combine(dir, MixedWav), MixRate, 2);
        return MixedWav;
    }

    /// <summary>
    /// The transcript is done and the 16 kHz copies were only its input (<see cref="SessionManifest.SpeechCopiesTemporary"/>):
    /// they are removed and session.json no longer lists them. A later transcript decodes the full tracks instead.
    /// This does not save session.json; a caller that saves should rather <see cref="DetachTemporarySpeechCopies"/>, save,
    /// then <see cref="DeleteDetachedSpeechCopies"/>, so session.json never names a copy that is gone.
    /// </summary>
    public static void DropTemporarySpeechCopies(string dir, SessionManifest m) =>
        DeleteDetachedSpeechCopies(dir, m, DetachTemporarySpeechCopies(m));

    /// <summary>The temporary 16 kHz copies taken out of a manifest, still on disk until <see cref="DeleteDetachedSpeechCopies"/>.</summary>
    public sealed class DetachedSpeechCopies
    {
        internal readonly List<(SourceTrack Source, string File, FileEntry? Entry)> Items = new();
        internal SpeechProcessingInfo? Processing;
        public IReadOnlyList<string> Files => Items.Select(i => i.File).ToList();
    }

    /// <summary>
    /// Takes the temporary 16 kHz copies out of <paramref name="m"/> (sources, file list, SpeechCopiesTemporary,
    /// SpeechProcessing) without touching the disk: save session.json, then delete them.
    /// </summary>
    public static DetachedSpeechCopies DetachTemporarySpeechCopies(SessionManifest m)
    {
        var d = new DetachedSpeechCopies();
        if (!m.SpeechCopiesTemporary) return d;
        foreach (var s in m.Sources)
        {
            if (s.SpeechFile is not { } f) continue;
            d.Items.Add((s, f, m.Files.FirstOrDefault(e => e.Name == f)));
            s.SpeechFile = null;
            m.Files.RemoveAll(e => e.Name == f);
        }
        d.Processing = m.SpeechProcessing;
        m.SpeechCopiesTemporary = false;
        m.SpeechProcessing = null;
        return d;
    }

    /// <summary>
    /// Deletes the detached copies. One that cannot be deleted is put back in <paramref name="m"/> (it is still there):
    /// true then, and session.json must be saved again.
    /// </summary>
    public static bool DeleteDetachedSpeechCopies(string dir, SessionManifest m, DetachedSpeechCopies d)
    {
        var removed = new List<string>();
        var relisted = false;
        foreach (var item in d.Items)
        {
            try
            {
                File.Delete(Path.Combine(dir, item.File));
                removed.Add(item.File);
            }
            catch (Exception ex)
            {
                // listed again: the file is there
                Log.Error($"could not remove the speech copy {item.File}", ex);
                Reattach(m, d, item);
                relisted = true;
            }
        }
        if (removed.Count > 0) Log.Info($"session {m.Id}: transcript done, speech copies removed: {string.Join(", ", removed)}");
        return relisted;
    }

    /// <summary>Puts every detached copy back in <paramref name="m"/> (session.json could not be saved without them, so they stay).</summary>
    public static void ReattachSpeechCopies(SessionManifest m, DetachedSpeechCopies d)
    {
        foreach (var item in d.Items) Reattach(m, d, item);
        if (d.Items.Count > 0) Log.Info($"session {m.Id}: speech copies kept, session.json could not be updated without them");
    }

    private static void Reattach(SessionManifest m, DetachedSpeechCopies d, (SourceTrack Source, string File, FileEntry? Entry) item)
    {
        item.Source.SpeechFile = item.File;
        if (item.Entry is not null && !m.Files.Any(e => e.Name == item.File)) m.Files.Add(item.Entry);
        m.SpeechCopiesTemporary = true;
        m.SpeechProcessing = d.Processing;
    }
    /// <summary>
    /// Encodes one track's 16-bit WAV to a mono file of <paramref name="format"/> (Opus 48 kHz, or FLAC at the capture
    /// rate) beside it. False on a failure, which keeps the WAV (and says so): a recording is never lost to the encoder.
    /// A track without a single sample stays its (valid, 44-byte) WAV: there is nothing to compress, and an empty FLAC
    /// is not read by every decoder.
    /// </summary>
    private static bool Compress(SessionManifest m, string dir, SourceTrack s, TrackFormat format)
    {
        if (!s.File.EndsWith(".wav", StringComparison.OrdinalIgnoreCase)) return false;
        var name = Path.ChangeExtension(s.File, format.Extension);
        try
        {
            if (IsEmptyWav(Path.Combine(dir, s.File)))
            {
                Log.Info($"{s.Kind}: {s.File} holds no sample, kept as it is (not encoded to {format.Name})");
                return false;
            }
            using (var src = AudioFiles.Open(Path.Combine(dir, s.File)))
                format.Write(Path.Combine(dir, name), src);
            return true;
        }
        catch (Exception ex)
        {
            Log.Error($"{s.Kind}: {format.Name} encoding failed, {s.File} kept", ex);
            lock (m.Warnings) m.Warnings.Add($"{name} could not be encoded ({ex.Message}); {s.File} kept instead");
            return false;
        }
    }

    private static bool IsEmptyWav(string path)
    {
        using var r = new WaveFileReader(path);
        return r.Length == 0;
    }

    /// <summary>How long <see cref="RemoveEncodedWav"/> keeps trying to remove a WAV something holds open (a player, a virus scan).</summary>
    internal static readonly int[] SwapRetryMs = { 100, 250, 500, 1000 };

    /// <summary>The track's Opus (FLAC) file is complete: session.json names it as the track from now on.</summary>
    private static void PointAtEncoded(SourceTrack s, TrackFormat format)
    {
        s.File = Path.ChangeExtension(s.File, format.Extension);
        if (format.Lossless == false) s.SampleRate = OpusAudio.Rate;
        s.Channels = 1;
        s.Codec = format.Codec;
    }

    /// <summary>
    /// Removes the WAV a track was encoded from (the session.json on disk no longer names it). A WAV still held open
    /// after a few tries stays: the reason is returned (session.json lists it again and a warning says so), so the
    /// folder and its file list always agree. Null when it was removed.
    /// </summary>
    private static string? RemoveEncodedWav(SessionManifest m, string dir, SourceTrack s, string wavName, long wavBytes)
    {
        var wav = Path.Combine(dir, wavName);
        string? left = null;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                File.Delete(wav);
                break;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt < SwapRetryMs.Length)
                {
                    Thread.Sleep(SwapRetryMs[attempt]);
                    continue;
                }
                // the encoded file is complete, so it is the track; the WAV (the same audio) stays, listed
                Log.Error($"could not remove {wav} after encoding", ex);
                lock (m.Warnings) m.Warnings.Add($"{wavName} could not be removed after it was encoded to {s.File} ({ex.Message}); it holds the same audio and can be deleted");
                left = "it could not be removed (in use)";
                break;
            }
        }
        if (left is null) Checkpoint?.Invoke("removed " + wavName, dir);
        Log.Info($"{s.Kind}: {wavName} ({wavBytes} bytes) encoded to {s.File} ({new FileInfo(Path.Combine(dir, s.File)).Length} bytes){(left is null ? "" : ", the WAV kept (in use)")}");
        return left;
    }

    /// <summary>
    /// session.json as it stands part way through the save (before the encoding, or while the WAVs are removed): what is
    /// in the folder right now, with a warning that is true only if the save stops here, and a transcript that was to
    /// run marked interrupted so it is queued again at the next start. The file list is built again for the final save.
    /// False when session.json could not be written (after a few tries): the one on disk is then the last one written.
    /// </summary>
    private static bool SaveInterim(SessionManifest m, string dir, string warning, IReadOnlyDictionary<string, string> leftovers, IReadOnlyCollection<string> pending)
    {
        m.Warnings.Add(warning);
        var status = m.Transcript.Status;
        var error = m.Transcript.Error;
        if (status == "pending")
        {
            m.Transcript.Status = "interrupted";
            m.Transcript.Error = "RecBox closed while the recording was being saved";
        }
        try
        {
            DescribeFiles(m, leftovers, pending);
            SaveWithRetry(m, dir);
            return true;
        }
        catch (Exception ex)
        {
            Log.Error("could not write session.json part way through the save", ex);
            return false;
        }
        finally
        {
            m.Warnings.Remove(warning);
            m.Transcript.Status = status;
            m.Transcript.Error = error;
            m.Files.Clear();
            Checkpoint?.Invoke("interim", dir);
        }
    }
    private static void WriteMixedSpeech(SessionManifest m, string dir, SpeechProcessingInfo? cleaned)
    {
        var target = Path.Combine(dir, "mixed_16k.wav");
        var plain = m.Sources.Select(s => Path.Combine(dir, s.SpeechFile!)).ToList();
        if (cleaned is not null)
        {
            var mic = m.Sources.Single(s => s.Kind == "mic");
            var speaker = m.Sources.Single(s => s.Kind == "speaker");
            var result = SpeechProcessor.MixNormalized(Path.Combine(dir, mic.SpeechFile!), Path.Combine(dir, speaker.SpeechFile!), target);
            Note(m, cleaned, result);
            if (result.Status == SpeechProcessor.Processed) return;
        }
        Mix(plain, target, SpeechRate, 1);
    }

    private static void Note(SessionManifest m, SpeechProcessingInfo cleaned, ProcessedFile result)
    {
        cleaned.Files.Add(result);
        Log.Info($"speech copy {result.File}: {result.Status}, gain {result.GainDb?.ToString() ?? $"mic {result.MicGainDb} speaker {result.SpeakerGainDb}"} dB, output peak {result.OutputPeakDbfs} dBFS");
        if (result.Status == SpeechProcessor.Failed)
            m.Warnings.Add($"{result.File}: could not be cleaned up, the plain copy was kept ({result.Error})");
    }

    private static void RemoveParts(string dir, IEnumerable<SegmentInfo> segs)
    {
        var removed = new List<string>();
        foreach (var s in segs)
        {
            var p = Path.Combine(dir, s.File);
            try
            {
                if (File.Exists(p))
                {
                    var size = new FileInfo(p).Length;
                    File.Delete(p);
                    removed.Add($"{s.File} ({size} bytes)");
                }
            }
            catch (Exception ex)
            {
                Log.Error($"could not remove part file {p}", ex);
            }
        }
        if (removed.Count > 0) Log.Info($"removed merged part files in {dir}: {string.Join(", ", removed)}");
    }

    private static void DescribeFiles(SessionManifest m, IReadOnlyDictionary<string, string> leftovers, IReadOnlyCollection<string>? pending = null)
    {
        // says "cleaned" only for a file that really was: a failed or silent one is still the plain copy
        string Clean(string file, string how) =>
            m.SpeechProcessing?.Files.Any(f => f.File == file && f.Status == SpeechProcessor.Processed) == true ? $", {how}" : "";
        var Temporary = m.SpeechCopiesTemporary ? "; removed once the transcript is done (Settings: Keep speech copies)" : "";

        foreach (var s in m.Sources)
        {
            var who = s.Kind == "mic" ? "your microphone (you)" : "system audio (the other side of a call, videos, anything playing)";
            m.Files.Add(new FileEntry { Name = s.File, Description = $"{who}, {s.SampleRate} Hz, {s.Channels} ch, {AudioFiles.Describe(s.File)}, raw" });
            if (s.SpeechFile is not null)
                m.Files.Add(new FileEntry { Name = s.SpeechFile, Description = $"{who}, 16 kHz mono{Clean(s.SpeechFile, "hum filtered and peak-normalized")}, for speech recognition or an LLM{Temporary}" });
            if (leftovers.FirstOrDefault(f => f.Key != s.File && Path.GetFileNameWithoutExtension(f.Key) == Path.GetFileNameWithoutExtension(s.File)) is { Key: { } left, Value: var why })
                m.Files.Add(new FileEntry { Name = left, Description = $"{who}, the 16-bit WAV {s.File} was encoded from: {why}, same audio, can be deleted" });
            else if (pending?.FirstOrDefault(f => Path.GetFileNameWithoutExtension(f) == Path.GetFileNameWithoutExtension(s.File) && f != s.File) is { } going)
                m.Files.Add(new FileEntry { Name = going, Description = $"{who}, the 16-bit WAV {s.File} was encoded from: same audio, removed once the save completes" });
        }
        if (m.MixedFile is not null)
            m.Files.Add(new FileEntry
            {
                Name = m.MixedFile,
                Description = m.MixedFile == MixedWav
                    ? "microphone and system audio mixed, 48 kHz stereo, 16-bit, raw (only peaks above -2 dBFS softened, so the sum never clips)"
                    : $"microphone and system audio mixed, 48 kHz mono, {AudioFiles.Describe(m.MixedFile)}, raw (only peaks above -2 dBFS softened, so the sum never clips)",
            });
        if (m.MixedSpeechFile is not null)
            m.Files.Add(new FileEntry { Name = m.MixedSpeechFile, Description = $"microphone and system audio mixed, 16 kHz mono{Clean(m.MixedSpeechFile, "hum filtered, each source peak-normalized, then limited")}, for speech recognition or an LLM" });
        m.Files.Add(new FileEntry { Name = SessionManifest.FileName, Description = "this file: times, devices, device switches, file list" });
    }
}

/// <summary>
/// Leaves everything below -2 dBFS untouched and bends louder peaks smoothly under -1 dBFS, so a 16-bit file never
/// clips: the mic + system audio sum, and loopback audio that arrives above full scale (eval I9).
/// </summary>
public sealed class SoftLimiter : ISampleProvider
{
    public const float Knee = 0.7943f;    // -2 dBFS
    public const float Ceiling = 0.8913f; // -1 dBFS

    private readonly ISampleProvider _src;

    public SoftLimiter(ISampleProvider src) => _src = src;

    public WaveFormat WaveFormat => _src.WaveFormat;

    public static float Limit(float x)
    {
        var a = Math.Abs(x);
        if (a <= Knee || float.IsNaN(x)) return float.IsNaN(x) ? 0 : x;
        var room = Ceiling - Knee;
        var y = Knee + room * (float)Math.Tanh((a - Knee) / room);
        return x < 0 ? -y : y;
    }

    public int Read(float[] buffer, int offset, int count)
    {
        var n = _src.Read(buffer, offset, count);
        for (var i = offset; i < offset + n; i++) buffer[i] = Limit(buffer[i]);
        return n;
    }
}
