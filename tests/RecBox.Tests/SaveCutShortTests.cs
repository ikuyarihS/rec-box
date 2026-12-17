using System.Diagnostics;
using NAudio.Wave;
using RecBox.Core;
using RecBox.Core.Audio;
using RecBox.Core.Session;
using RecBox.Core.Settings;
using RecBox.Core.Transcription;
using Whisper.net.Ggml;
using Xunit;

namespace RecBox.Tests;

/// <summary>
/// A save cut short while the tracks are being compressed (a crash, a forced restart, kill -9): session.json is
/// already there, listing the complete WAVs and the 16 kHz copies, so the app lists the folder, queues its transcript
/// again at the next start and transcribes it; the encoder's unfinished .tmp files are removed when the folder is opened.
/// </summary>
[Collection("serial")]
public sealed class SaveCutShortTests : IDisposable
{
    private readonly string _home = Path.Combine(Path.GetTempPath(), "recbox-tests", "cut-" + Guid.NewGuid().ToString("N"));
    private readonly string? _oldHome = Environment.GetEnvironmentVariable("RECBOX_HOME");

    public SaveCutShortTests()
    {
        Directory.CreateDirectory(_home);
        Environment.SetEnvironmentVariable("RECBOX_HOME", _home);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("RECBOX_HOME", _oldHome);
        try { Directory.Delete(_home, true); } catch { }
    }

    /// <summary>Calls back on the saving thread, at the moment the step is reported (Progress&lt;T&gt; would post it later).</summary>
    private sealed class AtOnce(Action<string> on) : IProgress<string>
    {
        public void Report(string value) => on(value);
    }

    private static SourceRecorder Part(SourceKind kind, string dir, Stopwatch clock, int seconds, double amp)
    {
        const int rate = 48000;
        var rec = new SourceRecorder(kind, null, dir, clock);
        var file = $"{rec.KindName}.part1.wav";
        using (var w = new WaveFileWriter(Path.Combine(dir, file), WaveFormat.CreateIeeeFloatWaveFormat(rate, 2)))
        {
            var buf = new float[rate * 2];
            for (var s = 0; s < seconds; s++)
            {
                for (var i = 0; i < rate; i++) buf[2 * i] = buf[2 * i + 1] = (float)(amp * Math.Sin(2 * Math.PI * 200 * (s * rate + i) / rate));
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

    private static ProcessStartInfo Succeed(WorkerRequest r) =>
        new("cmd.exe", "/c echo {\"ok\":true,\"runtime\":\"Cpu\",\"tracks\":[" + string.Join(",", r.Inputs.Select(_ => "[{\"start\":1,\"end\":2,\"text\":\" words\"}]")) + "]}> \"" + r.Output + "\"");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task KilledWhileEncoding_TheFolderHasSessionJson_ListingTheWavs_AndIsTranscribed(bool lossless)
    {
        var dir = Path.Combine(_home, "saving");
        Directory.CreateDirectory(dir);
        var clock = Stopwatch.StartNew();
        var mic = Part(SourceKind.Mic, dir, clock, 4, 0.3);
        var speaker = Part(SourceKind.Speaker, dir, clock, 4, 0.5);
        Directory.CreateDirectory(AppPaths.ModelsDir);
        var model = WhisperModels.Get("base");
        if (!File.Exists(model.Path)) File.WriteAllBytes(model.Path, new byte[4096]); // the fake worker never reads it
        var settings = new AppSettings
        {
            OutputFolder = Path.Combine(_home, "recordings"), SaveMixed = true, CleanSpeechCopies = true, TranscribeEnabled = true,
            LosslessTracks = lossless, WhisperModel = "base", UseGpu = false,
        };

        // the folder exactly as it is when the encoding starts: what a kill at that moment leaves behind
        var cut = Path.Combine(settings.OutputFolder, "cut");
        var snapped = false;
        var progress = new AtOnce(step =>
        {
            if (step != Loc.T("save_compressing")) return;
            Directory.CreateDirectory(cut);
            // a kill closes the save's saving.lock and the OS deletes it, so the snapshot has none
            Assert.True(File.Exists(Path.Combine(dir, SessionFinalizer.SavingMarkerName)));
            foreach (var f in Directory.GetFiles(dir))
                if (Path.GetFileName(f) != SessionFinalizer.SavingMarkerName) File.Copy(f, Path.Combine(cut, Path.GetFileName(f)));
            snapped = true;
        });
        await RecordingSession.FromParts(dir, settings, mic, speaker).StopAndSaveAsync(progress);
        Assert.True(snapped);
        var ext = lossless ? ".flac" : ".opus";
        // and the encoder's half-written files
        foreach (var k in new[] { "mic", "speaker", "mixed" }) File.WriteAllBytes(Path.Combine(cut, k + ext + ".tmp"), new byte[5000]);

        var m = SessionManifest.Load(cut);
        Assert.NotNull(m);
        Assert.Equal(new[] { "mic.wav", "speaker.wav" }, m!.Sources.Select(s => s.File).ToArray());
        Assert.All(m.Sources, s => Assert.Equal(SessionFinalizer.WavCodec, s.Codec));
        Assert.Equal(new[] { "mic_16k.wav", "speaker_16k.wav" }, m.Sources.Select(s => s.SpeechFile).ToArray());
        Assert.Null(m.MixedFile);
        Assert.Contains(SessionFinalizer.EncodingCutShortWarning, m.Warnings);
        foreach (var f in m.Files) Assert.True(File.Exists(Path.Combine(cut, f.Name)), $"{f.Name} listed but not in the folder");
        foreach (var f in Directory.GetFiles(cut, "*.wav")) Assert.Contains(m.Files, e => e.Name == Path.GetFileName(f));
        foreach (var s in m.Sources) Assert.InRange(AudioFiles.Seconds(Path.Combine(cut, s.File)), 3.9, 4.5);
        // a transcript that was to run: queued again at the next start
        Assert.Equal("interrupted", m.Transcript.Status);
        Assert.Contains(cut, TranscriptionService.InterruptedSessions(settings.OutputFolder));

        // the completed save never says it was cut short, and its transcript is pending as before
        var done = SessionManifest.Load(dir)!;
        Assert.DoesNotContain(SessionFinalizer.EncodingCutShortWarning, done.Warnings);
        Assert.Equal("pending", done.Transcript.Status);
        Assert.Null(done.Transcript.Error);
        Assert.All(done.Sources, s => Assert.EndsWith(ext, s.File));

        // opened and transcribed: the unfinished encoder files go, the transcript is made from the 16 kHz copies
        var info = await TranscriptionService.TranscribeSessionAsync(cut, m, settings, null, CancellationToken.None, new WorkerRunner { Launch = Succeed })
            .WaitAsync(TimeSpan.FromSeconds(60));
        Assert.Equal("done", info.Status);
        Assert.Empty(Directory.GetFiles(cut, "*.tmp"));
        Assert.True(File.Exists(Path.Combine(cut, "transcript.md")));
        var after = SessionManifest.Load(cut)!;
        Assert.Equal("done", after.Transcript.Status);
        foreach (var f in after.Files) Assert.True(File.Exists(Path.Combine(cut, f.Name)), $"{f.Name} listed but not in the folder");
    }

    private void FakeModel()
    {
        Directory.CreateDirectory(AppPaths.ModelsDir);
        var model = WhisperModels.Get("base");
        if (!File.Exists(model.Path)) File.WriteAllBytes(model.Path, new byte[4096]);
    }

    /// <summary>
    /// The swap after the encoding: session.json names the encoded files before any WAV goes, and is written again after
    /// each WAV is removed. speaker.wav is held open, so its removal retries for about 2 s after mic.wav is gone: every
    /// session.json on disk in that time (what a kill then leaves) names mic.opus and speaker.opus as the tracks, no
    /// longer lists the removed mic.wav, and lists speaker.wav (still there) beside its encoded track.
    /// </summary>
    [Fact]
    public async Task KilledWhileTheWavsAreRemoved_SessionJsonNeverNamesAFileThatIsGone()
    {
        var dir = Path.Combine(_home, "swap");
        Directory.CreateDirectory(dir);
        var clock = Stopwatch.StartNew();
        var mic = Part(SourceKind.Mic, dir, clock, 3, 0.3);
        var speaker = Part(SourceKind.Speaker, dir, clock, 3, 0.5);
        var settings = new AppSettings { SaveMixed = true, CleanSpeechCopies = true, TranscribeEnabled = true };
        var held = Path.Combine(dir, "speaker.wav");
        File.WriteAllBytes(held, Array.Empty<byte>());
        var json = Path.Combine(dir, SessionManifest.FileName);
        var seen = new List<SessionManifest>();
        using (new FileStream(held, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            var save = Task.Run(() => RecordingSession.FromParts(dir, settings, mic, speaker).StopAndSaveAsync());
            while (!save.IsCompleted)
            {
                try
                {
                    if (File.Exists(json) && SessionManifest.Load(dir) is { } snap && snap.Warnings.Contains(SessionFinalizer.EncodedCutShortWarning))
                    {
                        // the tracks it names are the encoded files, never removed: they are there
                        foreach (var s in snap.Sources) Assert.True(File.Exists(Path.Combine(dir, s.File)), $"track {s.File} named but gone");
                        seen.Add(snap);
                    }
                }
                catch (IOException) { } // session.json being replaced at that instant
                await Task.Delay(20);
            }
            await save;
        }

        Assert.NotEmpty(seen);
        Assert.All(seen, snap =>
        {
            Assert.Equal(new[] { "mic.opus", "speaker.opus" }, snap.Sources.Select(s => s.File).ToArray());
            Assert.All(snap.Sources, s => Assert.Equal(OpusAudio.Codec, s.Codec));
            Assert.Equal("interrupted", snap.Transcript.Status);
            Assert.Contains(snap.Files, e => e.Name == "speaker.wav");
        });
        // mic.wav went first: once it was gone, session.json was written without it before speaker.wav's retries ended
        Assert.Contains(seen, snap => snap.Files.All(e => e.Name != "mic.wav") && snap.Files.Any(e => e.Name == "speaker.wav" && e.Description.Contains("removed once the save completes")));
        var done = SessionManifest.Load(dir)!;
        Assert.DoesNotContain(SessionFinalizer.EncodedCutShortWarning, done.Warnings);
        Assert.Equal("pending", done.Transcript.Status);
        Assert.Contains(done.Files, e => e.Name == "speaker.wav" && e.Description.Contains("could not be removed (in use)"));
    }

    /// <summary>Every file the session.json on disk names is in the folder (what a crash at that instant leaves).</summary>
    private static void AssertNamedFilesThere(string dir, string when)
    {
        var m = SessionManifest.Load(dir);
        if (m is null) return;
        foreach (var s in m.Sources)
        {
            Assert.True(File.Exists(Path.Combine(dir, s.File)), $"{when}: track {s.File} named but gone");
            if (s.SpeechFile is not null) Assert.True(File.Exists(Path.Combine(dir, s.SpeechFile)), $"{when}: {s.SpeechFile} named but gone");
        }
        foreach (var e in m.Files) Assert.True(File.Exists(Path.Combine(dir, e.Name)), $"{when}: {e.Name} listed but gone");
    }

    /// <summary>
    /// A WAV goes only once a session.json that no longer names it is on disk. Here that write fails for mic.wav
    /// (session.json held open, read share only, through every retry): mic.wav stays, listed beside mic.opus with a
    /// warning, and speaker.wav (whose write succeeds) goes. After every step, every file session.json names is there.
    /// </summary>
    [Fact]
    public async Task SessionJsonUnwritable_WhenAWavWouldGo_TheWavStaysListed()
    {
        var dir = Path.Combine(_home, "held-json");
        Directory.CreateDirectory(dir);
        var clock = Stopwatch.StartNew();
        var mic = Part(SourceKind.Mic, dir, clock, 3, 0.3);
        var speaker = Part(SourceKind.Speaker, dir, clock, 3, 0.5);
        var settings = new AppSettings { SaveMixed = false, CleanSpeechCopies = false, TranscribeEnabled = true };
        FileStream? hold = null;
        var step = 0;
        var steps = new List<string>();
        SessionFinalizer.Checkpoint = (what, d) =>
        {
            if (d != dir) return;
            AssertNamedFilesThere(dir, what);
            steps.Add(what);
            // held from the session.json written before the encoding until the next write has failed
            if (step == 0) hold = new FileStream(Path.Combine(dir, SessionManifest.FileName), FileMode.Open, FileAccess.Read, FileShare.Read);
            if (step == 1) hold?.Dispose();
            step++;
        };
        SessionManifest done;
        try
        {
            done = await RecordingSession.FromParts(dir, settings, mic, speaker).StopAndSaveAsync();
        }
        finally
        {
            SessionFinalizer.Checkpoint = null;
            hold?.Dispose();
        }

        Assert.Contains("removed speaker.wav", steps);
        Assert.DoesNotContain("removed mic.wav", steps);
        Assert.Equal(new[] { "mic.opus", "speaker.opus" }, done.Sources.Select(s => s.File).ToArray());
        Assert.True(File.Exists(Path.Combine(dir, "mic.wav")));
        Assert.False(File.Exists(Path.Combine(dir, "speaker.wav")));
        Assert.Contains(done.Files, e => e.Name == "mic.wav" && e.Description.Contains("session.json could not be updated"));
        Assert.Contains(done.Warnings, w => w.StartsWith("mic.wav was kept after it was encoded to mic.opus"));
        Assert.Equal("pending", done.Transcript.Status);
        var disk = Directory.GetFiles(dir).Select(Path.GetFileName).OrderBy(x => x).ToArray();
        Assert.Equal(done.Files.Select(e => e.Name).OrderBy(x => x).ToArray(), disk);
    }

    /// <summary>
    /// session.json cannot be written from the start of the encoding to the end: the save fails (as 1.3.7's did), but
    /// no WAV was removed, so the session.json on disk (the one written before the encoding) names the WAVs, which are
    /// there; its transcript is queued again and made from them. No half-written session.json.tmp is left.
    /// </summary>
    [Fact]
    public async Task SessionJsonUnwritable_ToTheEnd_TheSaveFails_AndTheRecordingIsTheListedWavs()
    {
        var dir = Path.Combine(_home, "held-json-end");
        Directory.CreateDirectory(dir);
        var clock = Stopwatch.StartNew();
        var mic = Part(SourceKind.Mic, dir, clock, 3, 0.3);
        var speaker = Part(SourceKind.Speaker, dir, clock, 3, 0.5);
        FakeModel();
        var settings = new AppSettings { OutputFolder = _home, SaveMixed = true, TranscribeEnabled = true, WhisperModel = "base", UseGpu = false };
        FileStream? hold = null;
        SessionFinalizer.Checkpoint = (what, d) =>
        {
            if (d != dir) return;
            AssertNamedFilesThere(dir, what);
            hold ??= new FileStream(Path.Combine(dir, SessionManifest.FileName), FileMode.Open, FileAccess.Read, FileShare.Read);
        };
        try
        {
            await Assert.ThrowsAnyAsync<Exception>(() => RecordingSession.FromParts(dir, settings, mic, speaker).StopAndSaveAsync());
        }
        finally
        {
            SessionFinalizer.Checkpoint = null;
            hold?.Dispose();
        }

        AssertNamedFilesThere(dir, "after the failed save");
        Assert.False(File.Exists(Path.Combine(dir, SessionManifest.FileName + ".tmp")));
        var m = SessionManifest.Load(dir)!;
        Assert.Equal(new[] { "mic.wav", "speaker.wav" }, m.Sources.Select(s => s.File).ToArray());
        Assert.Equal("interrupted", m.Transcript.Status);
        Assert.Contains(SessionFinalizer.EncodingCutShortWarning, m.Warnings);
        Assert.Contains(dir, TranscriptionService.InterruptedSessions(_home));

        var info = await TranscriptionService.TranscribeSessionAsync(dir, m, settings, null, CancellationToken.None, new WorkerRunner { Launch = Succeed })
            .WaitAsync(TimeSpan.FromSeconds(60));
        Assert.Equal("done", info.Status);
        AssertNamedFilesThere(dir, "after the transcript");
    }

    /// <summary>
    /// The transcript is done but session.json cannot be written (held open): the temporary 16 kHz copies are not
    /// deleted, since the session.json on disk still names them.
    /// </summary>
    [Fact]
    public async Task TranscriptDone_SessionJsonUnwritable_TheCopiesStay()
    {
        var dir = Path.Combine(_home, "copies-json");
        Directory.CreateDirectory(dir);
        var clock = Stopwatch.StartNew();
        var mic = Part(SourceKind.Mic, dir, clock, 3, 0.3);
        var speaker = Part(SourceKind.Speaker, dir, clock, 3, 0.5);
        FakeModel();
        var settings = new AppSettings { OutputFolder = _home, SaveMixed = false, TranscribeEnabled = true, WhisperModel = "base", UseGpu = false };
        await RecordingSession.FromParts(dir, settings, mic, speaker).StopAndSaveAsync();
        var m = SessionManifest.Load(dir)!;
        Assert.True(m.SpeechCopiesTemporary);

        TranscriptInfo info;
        using (new FileStream(Path.Combine(dir, SessionManifest.FileName), FileMode.Open, FileAccess.Read, FileShare.Read))
            info = await TranscriptionService.TranscribeSessionAsync(dir, m, settings, null, CancellationToken.None, new WorkerRunner { Launch = Succeed })
                .WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal("done", info.Status);
        Assert.True(File.Exists(Path.Combine(dir, "mic_16k.wav")));
        Assert.True(File.Exists(Path.Combine(dir, "speaker_16k.wav")));
        AssertNamedFilesThere(dir, "after the transcript");
        Assert.Equal("mic_16k.wav", m.Sources.Single(s => s.Kind == "mic").SpeechFile);
        Assert.True(m.SpeechCopiesTemporary);
    }

    /// <summary>
    /// After the transcript, the temporary 16 kHz copies leave session.json before they are deleted; one that cannot be
    /// deleted (held open) is listed again, so the folder and its list agree.
    /// </summary>
    [Fact]
    public async Task TranscriptDone_ACopyHeldOpen_StaysListed_TheOtherGoes()
    {
        var dir = Path.Combine(_home, "copies");
        Directory.CreateDirectory(dir);
        var clock = Stopwatch.StartNew();
        var mic = Part(SourceKind.Mic, dir, clock, 3, 0.3);
        var speaker = Part(SourceKind.Speaker, dir, clock, 3, 0.5);
        FakeModel();
        var settings = new AppSettings { OutputFolder = _home, SaveMixed = false, TranscribeEnabled = true, WhisperModel = "base", UseGpu = false };
        await RecordingSession.FromParts(dir, settings, mic, speaker).StopAndSaveAsync();
        var m = SessionManifest.Load(dir)!;
        Assert.True(m.SpeechCopiesTemporary);

        TranscriptInfo info;
        using (new FileStream(Path.Combine(dir, "mic_16k.wav"), FileMode.Open, FileAccess.Read, FileShare.Read))
            info = await TranscriptionService.TranscribeSessionAsync(dir, m, settings, null, CancellationToken.None, new WorkerRunner { Launch = Succeed })
                .WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal("done", info.Status);
        var after = SessionManifest.Load(dir)!;
        Assert.Equal("done", after.Transcript.Status);
        Assert.Equal("mic_16k.wav", after.Sources.Single(s => s.Kind == "mic").SpeechFile);
        Assert.Null(after.Sources.Single(s => s.Kind == "speaker").SpeechFile);
        Assert.True(after.SpeechCopiesTemporary);
        Assert.False(File.Exists(Path.Combine(dir, "speaker_16k.wav")));
        var disk = Directory.GetFiles(dir).Select(Path.GetFileName).OrderBy(x => x).ToArray();
        Assert.Equal(after.Files.Select(f => f.Name).OrderBy(x => x).ToArray(), disk);
    }
}