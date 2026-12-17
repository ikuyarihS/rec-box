using System.Diagnostics;
using System.Security.Cryptography;
using NAudio.Wave;
using RecBox.Core.Audio;
using RecBox.Core.Session;
using RecBox.Core.Settings;
using RecBox.Core.Transcription;
using Xunit;

namespace RecBox.Tests;

/// <summary>
/// 1.3.8 smaller recordings: the full-quality tracks are mono, Opus 64 kbps (default) or FLAC (lossless setting); the
/// 16 kHz copies the transcript reads stay WAV, byte for byte the same whatever the format, and are removed once the
/// transcript is done unless Keep speech copies is on; every reader of a track (transcript fallback, silent-track
/// check, audio length) reads Opus and FLAC.
/// </summary>
public sealed class SmallerRecordingsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "recbox-tests", Guid.NewGuid().ToString("N"));

    public SmallerRecordingsTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    private static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    /// <summary>Speech-like test signal: a 180 Hz voice with harmonics, switched on and off every 0.7 s.</summary>
    private static float Voice(int i, int rate, double amp, int seed)
    {
        var t = (double)i / rate;
        var on = ((int)(t / 0.7) + seed) % 3 != 0;
        if (!on) return 0f;
        var f0 = 180 + 20 * Math.Sin(2 * Math.PI * 0.5 * t) + 40 * seed;
        var v = 0.6 * Math.Sin(2 * Math.PI * f0 * t) + 0.25 * Math.Sin(2 * Math.PI * 2 * f0 * t) + 0.1 * Math.Sin(2 * Math.PI * 3 * f0 * t);
        return (float)(amp * v);
    }

    private (string Dir, SessionManifest Manifest) Save(string name, bool lossless = false, bool keep = false, bool transcribe = true, int seconds = 6)
    {
        var dir = Path.Combine(_root, name);
        Directory.CreateDirectory(dir);
        var clock = Stopwatch.StartNew();
        var mic = PartRecorder(SourceKind.Mic, dir, clock, seconds, 0.3, 0);
        var speaker = PartRecorder(SourceKind.Speaker, dir, clock, seconds, 0.5, 1);
        var settings = new AppSettings
        {
            SaveMixed = true, CleanSpeechCopies = true, TranscribeEnabled = transcribe, LosslessTracks = lossless, KeepSpeechCopies = keep,
        };
        var session = RecordingSession.FromParts(dir, settings, mic, speaker);
        session.StopAndSaveAsync().GetAwaiter().GetResult();
        return (dir, SessionManifest.Load(dir)!);
    }

    private static SourceRecorder PartRecorder(SourceKind kind, string dir, Stopwatch clock, int seconds, double amp, int seed)
    {
        const int rate = 48000;
        var rec = new SourceRecorder(kind, null, dir, clock);
        var file = $"{rec.KindName}.part1.wav";
        using (var w = new WaveFileWriter(Path.Combine(dir, file), WaveFormat.CreateIeeeFloatWaveFormat(rate, 2)))
        {
            var buf = new float[rate * 2];
            for (var s = 0; s < seconds; s++)
            {
                for (var i = 0; i < rate; i++) buf[2 * i] = buf[2 * i + 1] = Voice(s * rate + i, rate, amp, seed);
                w.WriteSamples(buf, 0, buf.Length);
            }
        }
        rec.Segments.Add(new SegmentInfo
        {
            Index = 1, Device = "test", DeviceId = "test", Reason = "start", StartSeconds = 0, DurationSeconds = seconds,
            File = file, SampleRate = rate, Channels = 2, Encoding = "IeeeFloat 32-bit",
        });
        return rec;
    }

    private static float[] Read(string path)
    {
        using var r = AudioFiles.Open(path);
        var all = new List<float>();
        var buf = new float[48000];
        int n;
        while ((n = r.Read(buf, 0, buf.Length)) > 0) all.AddRange(buf.AsSpan(0, n).ToArray());
        return all.ToArray();
    }

    [Fact]
    public void Defaults_OpusAndSpeechCopiesOnlyForTheTranscript()
    {
        Assert.False(new AppSettings().LosslessTracks);
        Assert.False(new AppSettings().KeepSpeechCopies);
        // every 1.3.7 settings file says SaveSpeechCopy true: it does not keep the copies in 1.3.8
        var old = System.Text.Json.JsonSerializer.Deserialize<AppSettings>("{\"SaveSpeechCopy\": true, \"SaveMixed\": true}")!;
        Assert.False(old.KeepSpeechCopies);
        Assert.False(old.LosslessTracks);
    }

    [Fact]
    public void Save_Default_WritesMonoOpusTracks_AndTheTranscriptInputsAsTemporaryCopies()
    {
        var (dir, m) = Save("opus");

        Assert.Empty(m.Warnings);
        foreach (var f in new[] { "mic.opus", "speaker.opus", "mixed.opus", "mic_16k.wav", "speaker_16k.wav" })
        {
            Assert.True(File.Exists(Path.Combine(dir, f)), $"{f} missing");
            Assert.Contains(m.Files, e => e.Name == f);
        }
        // no full-rate WAV, no part, no temp file; mixed_16k.wav is no transcript input, so not written
        foreach (var f in new[] { "mic.wav", "speaker.wav", "mixed.wav", "mixed_16k.wav" }) Assert.False(File.Exists(Path.Combine(dir, f)), $"{f} written");
        Assert.Empty(Directory.GetFiles(dir, "*.part*.wav"));
        Assert.Empty(Directory.GetFiles(dir, "*.tmp"));
        Assert.Null(m.MixedSpeechFile);
        Assert.Equal("mixed.opus", m.MixedFile);
        Assert.True(m.SpeechCopiesTemporary);
        foreach (var s in m.Sources)
        {
            Assert.Equal($"{s.Kind}.opus", s.File);
            Assert.Equal(1, s.Channels);
            Assert.Equal(48000, s.SampleRate);
            Assert.Equal(OpusAudio.Codec, s.Codec);
            Assert.Contains(m.Files, e => e.Name == s.File && e.Description.Contains("1 ch, Opus 64 kbps"));
            Assert.Contains(m.Files, e => e.Name == s.SpeechFile && e.Description.Contains("removed once the transcript is done"));
        }
        Assert.Contains(m.Files, e => e.Name == "mixed.opus" && e.Description.Contains("48 kHz mono, Opus"));
        // about 64 kbps: a 6 s track is a few tens of kB (a 48 kHz stereo 16-bit WAV would be 1152 kB)
        foreach (var k in new[] { "mic", "speaker", "mixed" })
            Assert.InRange(new FileInfo(Path.Combine(dir, k + ".opus")).Length, 10_000, 70_000);
    }

    [Fact]
    public void SpeechCopies_AreTheSameBytes_WhateverTheFormatOrKeepSetting()
    {
        var (opus, _) = Save("opus");
        var (kept, keptM) = Save("kept", keep: true, transcribe: false);
        var (flac, _) = Save("flac", lossless: true);

        // what the transcript reads cannot change: the same bytes as the kept copies (the 1.3.7 way of making them)
        foreach (var f in new[] { "mic_16k.wav", "speaker_16k.wav" })
        {
            Assert.Equal(Hash(Path.Combine(kept, f)), Hash(Path.Combine(opus, f)));
            Assert.Equal(Hash(Path.Combine(kept, f)), Hash(Path.Combine(flac, f)));
        }
        // kept: mixed_16k.wav too, and nothing says they go away
        Assert.True(File.Exists(Path.Combine(kept, "mixed_16k.wav")));
        Assert.False(keptM.SpeechCopiesTemporary);
        Assert.DoesNotContain(keptM.Files, e => e.Description.Contains("removed once"));
    }

    [Fact]
    public void Save_NotTranscribing_NotKept_WritesNoSpeechCopies()
    {
        var (dir, m) = Save("plain", transcribe: false);
        Assert.Empty(Directory.GetFiles(dir, "*_16k.wav"));
        Assert.All(m.Sources, s => Assert.Null(s.SpeechFile));
        Assert.False(m.SpeechCopiesTemporary);
        Assert.Null(m.SpeechProcessing);
        Assert.Equal(new[] { "mic.opus", "mixed.opus", "session.json", "speaker.opus" }, Directory.GetFiles(dir).Select(Path.GetFileName).OrderBy(x => x).ToArray());
    }

    [Fact]
    public void TranscriptDone_RemovesTheTemporaryCopies_AndTheTracksStillRead()
    {
        var (dir, m) = Save("opus");
        SessionFinalizer.DropTemporarySpeechCopies(dir, m);
        m.Save(dir);
        var back = SessionManifest.Load(dir)!;

        Assert.Empty(Directory.GetFiles(dir, "*_16k.wav"));
        Assert.All(back.Sources, s => Assert.Null(s.SpeechFile));
        Assert.DoesNotContain(back.Files, e => e.Name.EndsWith("_16k.wav"));
        Assert.False(back.SpeechCopiesTemporary);
        Assert.Null(back.SpeechProcessing);

        // a later transcript decodes the Opus tracks: length, silence check and its 16 kHz input
        Assert.InRange(TranscriptionService.AudioSeconds(dir, back), 5.9, 6.2);
        Assert.False(TrackLevel.FileIsSilent(Path.Combine(dir, "mic.opus")));
        var input = Path.Combine(dir, "mic.whisper-tmp.wav");
        SessionFinalizer.WriteSpeechCopy(Path.Combine(dir, "mic.opus"), input);
        using var r = new WaveFileReader(input);
        Assert.Equal(16000, r.WaveFormat.SampleRate);
        Assert.Equal(1, r.WaveFormat.Channels);
        Assert.InRange(r.TotalTime.TotalSeconds, 5.9, 6.2);
    }

    [Fact]
    public void KeptCopies_StayAfterTheTranscript()
    {
        var (dir, m) = Save("kept", keep: true);
        SessionFinalizer.DropTemporarySpeechCopies(dir, m);
        Assert.Equal(3, Directory.GetFiles(dir, "*_16k.wav").Length);
        Assert.All(m.Sources, s => Assert.NotNull(s.SpeechFile));
    }

    [Fact]
    public void Lossless_WritesMonoFlac_EverySampleOfTheTrack()
    {
        var (dir, m) = Save("flac", lossless: true);
        Assert.Empty(m.Warnings);
        Assert.Equal("mixed.flac", m.MixedFile);
        foreach (var (k, amp, seed) in new[] { ("mic", 0.3, 0), ("speaker", 0.5, 1) })
        {
            var track = m.Sources.Single(s => s.Kind == k);
            Assert.Equal($"{k}.flac", track.File);
            Assert.Equal(FlacAudio.Codec, track.Codec);
            Assert.Equal(1, track.Channels);
            Assert.Equal(48000, track.SampleRate);
            Assert.Contains(m.Files, e => e.Name == track.File && e.Description.Contains("FLAC 16-bit (lossless)"));

            // read back by NAudio.Flac (not RecBox's writer): the 16-bit samples the track's WAV held, all of them
            var decoded = Read(Path.Combine(dir, track.File));
            Assert.Equal(6 * 48000, decoded.Length);
            for (var i = 0; i < decoded.Length; i++)
            {
                var wav16 = (short)(Math.Clamp(Voice(i, 48000, amp, seed), -1f, 1f) * short.MaxValue);
                var got = (int)Math.Round(decoded[i] * 32768);
                if (got != wav16) Assert.Fail($"{k}: sample {i} is {got}, the WAV had {wav16}");
            }
            // smaller than the same audio as a mono 16-bit WAV
            Assert.True(new FileInfo(Path.Combine(dir, track.File)).Length < decoded.Length * 2 * 0.7);
        }
    }

    [Fact]
    public void FlacFile_HasStreamInfo_WithTheSampleCountAndMd5()
    {
        var path = Path.Combine(_root, "tone.flac");
        var n = 48000 * 2 + 1234; // a short last block
        FlacAudio.Write(path, new ToneProvider(48000, n));
        var b = File.ReadAllBytes(path);
        Assert.True(b.AsSpan(0, 4).SequenceEqual("fLaC"u8));
        Assert.Equal(0x80, b[4]); // last metadata block, STREAMINFO
        Assert.Equal(34, b[7]);
        var rate = (b[18] << 12) | (b[19] << 4) | (b[20] >> 4);
        Assert.Equal(48000, rate);
        Assert.Equal(0, (b[20] >> 1) & 7); // mono
        long total = ((long)(b[21] & 0xF) << 32) | ((long)b[22] << 24) | ((long)b[23] << 16) | ((long)b[24] << 8) | b[25];
        Assert.Equal(n, total);

        var samples = Read(path);
        Assert.Equal(n, samples.Length);
        var pcm = new byte[n * 2];
        for (var i = 0; i < n; i++) BitConverter.TryWriteBytes(pcm.AsSpan(2 * i), (short)Math.Round(samples[i] * 32768));
        Assert.Equal(MD5.HashData(pcm), b.AsSpan(26, 16).ToArray());
        Assert.InRange(AudioFiles.Seconds(path), n / 48000.0 - 0.001, n / 48000.0 + 0.001);
    }

    /// <summary>
    /// NAudio.Flac drops (or leaves out of its length) a final frame of 16 bytes or less: the last frame is never
    /// CONSTANT, and a last block of 1 or 2 samples is stored as raw 31-bit residuals. Every length reads back exactly,
    /// sample for sample (negative and full-scale samples too), and the length the reader reports is the sample count.
    /// </summary>
    [Theory]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(3, false)]
    [InlineData(4096 + 1, true)]
    [InlineData(4096 + 1, false)]
    [InlineData(4096 + 2, false)]
    [InlineData(4096 + 15, true)]
    [InlineData(4096 + 63, false)]
    [InlineData(4096 + 1280, true)]
    [InlineData(4096 * 2, true)]
    [InlineData(4096 * 127 + 1, false)]
    [InlineData(4096 * 127 + 2, false)]
    [InlineData(4096 * 128 + 1, false)]
    [InlineData(4096 * 128 + 2, false)]
    public void FlacFile_LastFrame_AlwaysReadsBack(int n, bool silentTail)
    {
        var path = Path.Combine(_root, $"edge-{n}-{silentTail}.flac");
        var x = new float[n];
        for (var i = 0; i < n; i++) x[i] = silentTail && i >= 4096 ? 0f : (short)(0.3 * Math.Sin(i * 0.05 + 2) * 32767) / 32768f;
        if (!silentTail) x[n - 1] = n % 2 == 0 ? -1f : 32767 / 32768f;
        FlacAudio.Write(path, new ArrayProvider(x));
        var back = Read(path);
        Assert.Equal(n, back.Length);
        for (var i = 0; i < n; i++) Assert.Equal(x[i], back[i]);
        Assert.Equal(n / 48000.0, AudioFiles.Seconds(path), 6);
        // the reader let the file go: it can be removed at once
        File.Delete(path);
    }

    private sealed class ArrayProvider(float[] data) : ISampleProvider
    {
        private int _at;
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(48000, 1);

        public int Read(float[] buffer, int offset, int count)
        {
            var n = Math.Min(count, data.Length - _at);
            Array.Copy(data, _at, buffer, offset, n);
            _at += n;
            return n;
        }
    }

    [Fact]
    public void OpusTrack_SoundsLikeTheLosslessTrack()
    {
        var (flac, _) = Save("flac", lossless: true);
        var (opus, opusM) = Save("opus");
        foreach (var k in new[] { "mic", "speaker" })
        {
            var mono = Read(Path.Combine(flac, k + ".flac"));
            var decoded = Read(Path.Combine(opus, k + ".opus"));
            // the last page's granule cuts the encoder's padding: exactly the source's samples, no extra silence
            Assert.Equal(mono.Length, decoded.Length);
            Assert.Equal(opusM.Sources.Single(s => s.Kind == k).DurationSeconds, Math.Round(AudioFiles.Seconds(Path.Combine(opus, k + ".opus")), 3));
            Assert.InRange(opusM.Sources.Single(s => s.Kind == k).DurationSeconds, 5.9, 6.1);

            // the reader drops the encoder's pre-skip: the decoded track lines up with the lossless one (lag 0)
            var best = double.MinValue;
            var bestLag = 0;
            for (var lag = -960; lag <= 960; lag++)
            {
                double sig = 0, err = 0;
                for (var i = 48000; i < 5 * 48000; i++)
                {
                    var e = decoded[i + lag] - mono[i];
                    sig += mono[i] * mono[i];
                    err += e * e;
                }
                var snr = 10 * Math.Log10(sig / Math.Max(err, 1e-12));
                if (snr > best) (best, bestLag) = (snr, lag);
            }
            Assert.True(bestLag == 0 && best > 10, $"{k}: decoded Opus is {best:F1} dB SNR against FLAC at lag {bestLag}");

            // the perceptual codec keeps the envelope: 20 ms frame levels within 0.5 dB on average and 3 dB in 90 % of
            // frames (the real meeting clip measured 0.08 to 0.10 dB mean, at most 1.5 dB; this steady tone is harder)
            var diffs = new List<double>();
            for (var f = 50; f < 250; f++)
            {
                double a = 0, b = 0;
                for (var i = f * 960; i < (f + 1) * 960; i++)
                {
                    a += mono[i] * mono[i];
                    b += decoded[i] * decoded[i];
                }
                if (a < 1e-6) continue; // a silent frame
                diffs.Add(Math.Abs(10 * Math.Log10(b / a)));
            }
            Assert.True(diffs.Count > 100 && diffs.Average() < 0.5, $"{k}: frame levels differ by {diffs.Average():F2} dB on average");
            Assert.True(diffs.Count(x => x > 3) < diffs.Count / 10, $"{k}: {diffs.Count(x => x > 3)} of {diffs.Count} frames differ by more than 3 dB");
        }
    }

    [Fact]
    public void SilentOpus_IsSilent()
    {
        var silent = Path.Combine(_root, "silent.opus");
        OpusAudio.Write(silent, new SilenceProvider(48000, 3));
        Assert.True(TrackLevel.FileIsSilent(silent));
        Assert.InRange(AudioFiles.Seconds(silent), 2.9, 3.1);
        var silentFlac = Path.Combine(_root, "silent.flac");
        FlacAudio.Write(silentFlac, new SilenceProvider(48000, 3));
        Assert.True(TrackLevel.FileIsSilent(silentFlac));
    }
    [Fact]
    public void FailedEncode_KeepsTheWav_AndSaysSo()
    {
        var dir = Path.Combine(_root, "locked");
        Directory.CreateDirectory(dir);
        var clock = Stopwatch.StartNew();
        var mic = PartRecorder(SourceKind.Mic, dir, clock, 2, 0.3, 0);
        // a directory where mic.opus.tmp must go: the encoder cannot create it
        Directory.CreateDirectory(Path.Combine(dir, "mic.opus.tmp"));
        var settings = new AppSettings { KeepSpeechCopies = true, SaveMixed = true, SpeakerEnabled = false };
        var session = RecordingSession.FromParts(dir, settings, mic);
        session.StopAndSaveAsync().GetAwaiter().GetResult();
        var m = SessionManifest.Load(dir)!;

        var track = m.Sources.Single();
        Assert.Equal("mic.wav", track.File);
        Assert.Equal(SessionFinalizer.WavCodec, track.Codec);
        Assert.True(File.Exists(Path.Combine(dir, "mic.wav")));
        Assert.False(File.Exists(Path.Combine(dir, "mic.opus")));
        Assert.Contains(m.Warnings, w => w.Contains("mic.opus could not be encoded") && w.Contains("mic.wav kept"));
        Assert.Contains(m.Files, e => e.Name == "mic.wav" && e.Description.Contains("16-bit"));
    }

    [Theory]
    [InlineData(3 * 48000)]
    [InlineData(3 * 48000 + 1)]
    [InlineData(959)]
    [InlineData(1)]
    public void OpusFile_IsAValidOggOpusStream_WithTheRealPreSkip_AndTheEndTrimmed(int samples)
    {
        var path = Path.Combine(_root, $"tone-{samples}.opus");
        OpusAudio.Write(path, new ToneProvider(48000, samples));
        var bytes = File.ReadAllBytes(path);
        var pages = 0;
        long lastGranule = -1;
        var lastType = -1;
        for (var at = 0; at < bytes.Length;)
        {
            Assert.True(bytes.AsSpan(at, 4).SequenceEqual("OggS"u8), $"no page at byte {at}");
            int segs = bytes[at + 26];
            var len = 27 + segs;
            for (var i = 0; i < segs; i++) len += bytes[at + 27 + i];
            var page = bytes.AsSpan(at, len).ToArray();
            var stored = BitConverter.ToUInt32(page, 22);
            page[22] = page[23] = page[24] = page[25] = 0;
            // every page checks out
            Assert.Equal(stored, OpusAudio.OggCrc(page));
            if (pages == 0)
            {
                Assert.Equal(0x02, page[5]); // BOS
                Assert.True(page.AsSpan(27 + segs, 8).SequenceEqual("OpusHead"u8));
                Assert.Equal(1, page[27 + segs + 9]); // mono
                Assert.Equal(OpusAudio.LookaheadSamples, BitConverter.ToUInt16(page, 27 + segs + 10));
                Assert.Equal(48000u, BitConverter.ToUInt32(page, 27 + segs + 12));
            }
            // no empty packet anywhere (ffmpeg -xerror fails on one): a lacing value of 0 only ends a packet of 255 * k bytes
            for (var i = 0; i < segs; i++)
                if (page[27 + i] == 0) Assert.True(i > 0 && page[27 + i - 1] == 255, $"page {pages}: an empty packet");
            if (pages >= 2) Assert.True(lastType != 0x04, "a page after the EOS page");
            lastGranule = BitConverter.ToInt64(page, 6);
            lastType = page[5];
            pages++;
            at += len;
        }
        Assert.True(pages > 2);
        // the last page ends the stream at the last real sample: granule = pre-skip + the source's samples (RFC 7845 4.4)
        Assert.Equal(0x04, lastType);
        Assert.Equal(OpusAudio.LookaheadSamples + samples, lastGranule);
        Assert.Equal(samples, Read(path).Length);
        Assert.Equal(samples / 48000.0, AudioFiles.Seconds(path), 9);
    }

    [Fact]
    public void Flac_NoSample_IsNotWritten_AndANonFlacFileIsTurnedDown()
    {
        var path = Path.Combine(_root, "empty.flac");
        Assert.Throws<InvalidOperationException>(() => FlacAudio.Write(path, new ArrayProvider(Array.Empty<float>())));
        Assert.False(File.Exists(path));
        Assert.False(File.Exists(path + ".tmp"));
        // NAudio.Flac's reader ends the process from its finalizer when its constructor fails: never reached for a bad file
        var bad = Path.Combine(_root, "bad.flac");
        File.WriteAllBytes(bad, new byte[100]);
        Assert.Throws<InvalidDataException>(() => AudioFiles.Open(bad));
        Assert.Throws<FileNotFoundException>(() => AudioFiles.Open(Path.Combine(_root, "missing.flac")));
    }

    /// <summary>Every file in the folder is in session.json's file list, and every listed file is in the folder.</summary>
    private static void AssertFolderMatchesTheList(string dir, SessionManifest m)
    {
        var disk = Directory.GetFiles(dir).Select(Path.GetFileName).OrderBy(x => x).ToArray();
        var listed = m.Files.Select(f => f.Name).OrderBy(x => x).ToArray();
        Assert.Equal(listed, disk);
    }

    /// <summary>
    /// A recording stopped at once (0 s): no track has a sample. The tracks stay 44-byte WAVs (an empty FLAC is not
    /// read by libsndfile), with no warning, and session.json lists exactly what is in the folder.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EmptyTracks_StayEmptyWavs_ThatEveryReaderOpens(bool lossless)
    {
        var dir = Path.Combine(_root, $"empty-{lossless}");
        Directory.CreateDirectory(dir);
        var clock = new Stopwatch(); // never started: the session is 0 s long
        var mic = PartRecorder(SourceKind.Mic, dir, clock, 0, 0.3, 0);
        var speaker = PartRecorder(SourceKind.Speaker, dir, clock, 0, 0.5, 1);
        var settings = new AppSettings { SaveMixed = true, TranscribeEnabled = false, LosslessTracks = lossless };
        RecordingSession.FromParts(dir, settings, mic, speaker).StopAndSaveAsync().GetAwaiter().GetResult();
        var m = SessionManifest.Load(dir)!;

        Assert.Empty(m.Warnings);
        Assert.Empty(Directory.GetFiles(dir, "*.flac"));
        Assert.Empty(Directory.GetFiles(dir, "*.opus"));
        foreach (var s in m.Sources)
        {
            Assert.Equal($"{s.Kind}.wav", s.File);
            Assert.Equal(SessionFinalizer.WavCodec, s.Codec);
            Assert.Equal(0, AudioFiles.Seconds(Path.Combine(dir, s.File)));
        }
        Assert.Equal("mixed.wav", m.MixedFile);
        Assert.Equal(0, AudioFiles.Seconds(Path.Combine(dir, "mixed.wav")));
        AssertFolderMatchesTheList(dir, m);
    }

    /// <summary>
    /// A player holds mic.wav open (no delete sharing) through the whole save: the Opus file is the track, the WAV that
    /// cannot go is listed in session.json with a warning, so the folder and its list agree.
    /// </summary>
    [Fact]
    public void AWavHeldOpen_IsListedAndWarned_AfterTheEncodedFileReplacesIt()
    {
        var dir = Path.Combine(_root, "held");
        Directory.CreateDirectory(dir);
        var clock = Stopwatch.StartNew();
        var mic = PartRecorder(SourceKind.Mic, dir, clock, 2, 0.3, 0);
        var wav = Path.Combine(dir, "mic.wav");
        File.WriteAllBytes(wav, Array.Empty<byte>());
        var settings = new AppSettings { SaveMixed = false, SpeakerEnabled = false, TranscribeEnabled = false };
        SessionManifest m;
        using (new FileStream(wav, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            RecordingSession.FromParts(dir, settings, mic).StopAndSaveAsync().GetAwaiter().GetResult();
            m = SessionManifest.Load(dir)!;
            Assert.True(File.Exists(wav));
        }

        var track = m.Sources.Single();
        Assert.Equal("mic.opus", track.File);
        Assert.Equal(OpusAudio.Codec, track.Codec);
        Assert.Contains(m.Warnings, w => w.Contains("mic.wav could not be removed after it was encoded to mic.opus"));
        Assert.Contains(m.Files, e => e.Name == "mic.wav" && e.Description.Contains("could not be removed (in use)"));
        AssertFolderMatchesTheList(dir, m);
        // the same audio, both whole
        Assert.Equal(Math.Round(AudioFiles.Seconds(wav), 3), Math.Round(AudioFiles.Seconds(Path.Combine(dir, "mic.opus")), 3));
    }

    [Fact]
    public void StrayEncoderFiles_AreRemoved_ButNotOneStillBeingWritten()
    {
        var dir = Path.Combine(_root, "stray");
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, "mic.opus.tmp"), new byte[100]);
        File.WriteAllBytes(Path.Combine(dir, "mixed.flac.tmp"), new byte[100]);
        File.WriteAllBytes(Path.Combine(dir, "session.json.tmp"), new byte[10]); // not the encoder's
        using (new FileStream(Path.Combine(dir, "speaker.opus.tmp"), FileMode.Create, FileAccess.Write, FileShare.None))
        {
            var removed = SessionFinalizer.RemoveStrayTemp(dir);
            Assert.Equal(new[] { "mic.opus.tmp", "mixed.flac.tmp" }, removed.OrderBy(x => x).ToArray());
            Assert.True(File.Exists(Path.Combine(dir, "speaker.opus.tmp")));
        }
        Assert.True(File.Exists(Path.Combine(dir, "session.json.tmp")));
        // the kit's header repair of a folder clears them too
        File.WriteAllBytes(Path.Combine(dir, "mic.opus.tmp"), new byte[100]);
        RecBox.Core.Coaching.WavRepair.FixAll(dir);
        Assert.False(File.Exists(Path.Combine(dir, "mic.opus.tmp")));
        Assert.Empty(SessionFinalizer.RemoveStrayTemp(Path.Combine(_root, "no-such-folder")));
    }

    private sealed class ToneProvider(int rate, int samples) : ISampleProvider
    {
        private int _i;
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(rate, 1);

        public int Read(float[] buffer, int offset, int count)
        {
            var n = Math.Min(count, samples - _i);
            for (var k = 0; k < n; k++, _i++) buffer[offset + k] = (float)(0.3 * Math.Sin(2 * Math.PI * 440 * _i / rate));
            return n;
        }
    }

    private sealed class SilenceProvider(int rate, int seconds) : ISampleProvider
    {
        private int _left = rate * seconds;
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(rate, 1);

        public int Read(float[] buffer, int offset, int count)
        {
            var n = Math.Min(count, _left);
            Array.Clear(buffer, offset, n);
            _left -= n;
            return n;
        }
    }
}

