using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows.Threading;
using NAudio.Wave;
using RecBox.Core.Audio;
using RecBox.Core.Coaching;
using RecBox.Core.Session;
using RecBox.Core.Settings;
using RecBox.Core.Transcription;
using RecBox.ViewModels;
using Xunit;

namespace RecBox.Tests;

/// <summary>
/// Windows logs off while a recording runs or is being saved: the window's Closing handler starts the normal save, then
/// Closed blocks the UI thread and the process ends. Live lines, their translation, names and language must be on disk.
/// </summary>
[Collection("serial")]
public sealed class ShutdownSaveTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "recbox-tests", Guid.NewGuid().ToString("N"));

    public ShutdownSaveTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        WorkerStop.AppClosing(false); // the shutdown path marks the whole process as closing
        try { Directory.Delete(_root, true); } catch { }
    }

    public enum Start { Direct, ClosingFirst, RecordingWritten }

    [Theory]
    [InlineData(Start.Direct, false, "vi")]
    [InlineData(Start.ClosingFirst, false, "vi")]
    [InlineData(Start.ClosingFirst, true, "vi")]
    [InlineData(Start.ClosingFirst, false, "auto")]
    [InlineData(Start.RecordingWritten, false, "vi")]
    public void TheRestOfTheSaveIsWritten(Start start, bool liveTurnedOff, string language)
    {
        var dir = Path.Combine(_root, "rec");
        OnUiThread(() =>
        {
            var (vm, _) = Recording(dir, language, live: true);
            if (liveTurnedOff) Get<LiveRun>(vm, "_liveRun").TurnOff();
            End(vm, start);
        });

        var m = SessionManifest.Load(dir)!;
        Assert.Equal(language, m.Language?.Chosen);
        Assert.Contains("budget line", File.ReadAllText(Path.Combine(dir, "live-transcript.txt")));
        Assert.Contains(m.Files, f => f.Name == "live-transcript.json");
        Assert.Equal("Lan", m.Speakers?.You);
        Assert.Single(m.Sources);
    }

    [Theory]
    [InlineData(Start.Direct)]
    [InlineData(Start.ClosingFirst)]
    public void WithoutLiveText_LanguageAndNamesAreKept(Start start)
    {
        var dir = Path.Combine(_root, "rec");
        OnUiThread(() => End(Recording(dir, "vi", live: false).Vm, start));

        var m = SessionManifest.Load(dir)!;
        Assert.Equal("vi", m.Language?.Used);
        Assert.Equal("Lan", m.Speakers?.You);
        Assert.False(File.Exists(Path.Combine(dir, "live-transcript.txt")));
    }

    [Fact]
    public void TheTranslationSoFarIsKept_AndCountedOnce()
    {
        var dir = Path.Combine(_root, "rec");
        OnUiThread(() =>
        {
            var (vm, _) = Recording(dir, "vi", live: true);
            var translator = new LiveTranslator(new Echo(), "ja");
            Set(vm, "_translator", translator);
            translator.Post("k", "budget line", "en");
            Assert.True(SpinWait.SpinUntil(() => translator.Results.Count == 1, 10_000));
            End(vm, Start.ClosingFirst);
        });

        Assert.Equal(1, SessionManifest.Load(dir)!.Translation?.Calls);
    }

    /// <summary>The live worker is in the middle of a long piece: the lines shown so far are written, without waiting for it.</summary>
    [Theory]
    [InlineData(Start.Direct)]
    [InlineData(Start.ClosingFirst)]
    public void ABusyLiveWorker_DoesNotCostTheLinesSoFar(Start start)
    {
        var dir = Path.Combine(_root, "rec");
        var took = TimeSpan.Zero;
        OnUiThread(() =>
        {
            var worker = new Busy();
            var (vm, _) = Recording(dir, "vi", live: true, worker);
            var live = Get<LiveRun>(vm, "_liveRun").Current!;
            live.Start();
            live.Enqueue(new SpeechChunk(LiveSource.Mic, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5), new float[4 * 16000]));
            Assert.True(worker.Started.Wait(10_000));
            var sw = Stopwatch.StartNew();
            End(vm, start);
            took = sw.Elapsed;
        });

        Assert.Contains("budget line", File.ReadAllText(Path.Combine(dir, "live-transcript.txt")));
        Assert.InRange(took.TotalSeconds, 0, 3);
    }

    /// <summary>A close in the middle of the save (recording written, live text on the way) still waits for it.</summary>
    [Fact]
    public void ANormalCloseWaitsForTheLiveText()
    {
        var dir = Path.Combine(_root, "rec");
        OnUiThread(() =>
        {
            var (vm, _) = Recording(dir, "vi", live: true);
            var closing = vm.PrepareToExitAsync();
            PumpUntil(() => Get<RecordingSession?>(vm, "_session") is null);
            Assert.True(vm.HasRecordingToSave || closing.IsCompleted);
            PumpUntil(() => closing.IsCompleted);
            Assert.False(vm.HasWorkToFinish);
        });

        Assert.Contains("budget line", File.ReadAllText(Path.Combine(dir, "live-transcript.txt")));
    }

    private static void End(MainViewModel vm, Start start)
    {
        if (start != Start.Direct) _ = vm.PrepareToExitAsync(); // MainWindow.OnClosing
        if (start == Start.RecordingWritten) PumpUntil(() => Get<RecordingSession?>(vm, "_session") is null);
        if (vm.HasWorkToFinish) vm.FinishBeforeExitNow(); // MainWindow.OnClosed, nothing runs on this thread after it
    }

    private (MainViewModel Vm, RecordingSession Session) Recording(string dir, string language, bool live, ILiveWorker? worker = null)
    {
        Directory.CreateDirectory(dir);
        var settings = new AppSettings
        {
            OutputFolder = _root, MicEnabled = true, SpeakerEnabled = false, TranscribeEnabled = false,
            SaveMixed = false, CheckUpdatesOnStart = false, Language = language,
        };
        SettingsStore.Save(settings);
        var vm = new MainViewModel();
        Set(vm, "_coachBrief", "Me: Lan");
        var clock = Stopwatch.StartNew();
        var session = RecordingSession.FromParts(dir, settings, FinalizeRaceTests.PartRecorder(SourceKind.Mic, dir, clock, 2, 440));
        Set(vm, "_session", session);
        if (live)
        {
            var text = new LiveTranscriber(new LiveTranscriberOptions
            {
                Choice = new ModelChoice(WhisperModels.Get("base"), false, 1, "test"),
                Language = language,
                Clock = () => TimeSpan.FromSeconds(10),
                WorkerFactory = _ => worker ?? new Idle(),
                TempDir = Path.Combine(_root, "live"),
            });
            text.AddNote(TimeSpan.FromSeconds(1), "budget line");
            Get<LiveRun>(vm, "_liveRun").Begin(text);
        }
        return (vm, session);
    }

    private static FieldInfo Field(string name) =>
        typeof(MainViewModel).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic) ?? throw new MissingFieldException(name);
    private static T Get<T>(MainViewModel vm, string name) => (T)Field(name).GetValue(vm)!;
    private static void Set(MainViewModel vm, string name, object? value) => Field(name).SetValue(vm, value);

    private static void PumpUntil(Func<bool> done)
    {
        var until = DateTime.UtcNow.AddSeconds(30);
        while (!done())
        {
            Assert.True(DateTime.UtcNow < until, "not done in 30 s");
            var frame = new DispatcherFrame();
            _ = Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, () => frame.Continue = false);
            Dispatcher.PushFrame(frame);
        }
    }

    private static void OnUiThread(Action body)
    {
        Exception? failed = null;
        var t = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            try { body(); } catch (Exception ex) { failed = ex; }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        Assert.True(t.Join(TimeSpan.FromSeconds(60)), "the UI thread hangs");
        if (failed is not null) throw new Xunit.Sdk.XunitException(failed.ToString());
    }

    private sealed class Idle : ILiveWorker
    {
        public string? Runtime => "Cpu";
        public Task StartAsync(TimeSpan timeout, CancellationToken ct) => Task.CompletedTask;
        public Task<LiveReply> TranscribeAsync(LiveRequest request, TimeSpan timeout, CancellationToken ct) =>
            Task.FromResult(new LiveReply { Id = request.Id, Ok = true });
        public void Dispose() { }
    }

    /// <summary>A decode that goes on until the worker is ended, 1.5 s after it is asked to (as a real one is).</summary>
    private sealed class Busy : ILiveWorker
    {
        public ManualResetEventSlim Started { get; } = new();
        public string? Runtime => "Cpu";
        public Task StartAsync(TimeSpan timeout, CancellationToken ct) => Task.CompletedTask;
        public async Task<LiveReply> TranscribeAsync(LiveRequest request, TimeSpan timeout, CancellationToken ct)
        {
            Started.Set();
            try { await Task.Delay(Timeout.Infinite, ct); }
            catch (OperationCanceledException) { await Task.Delay(1500, CancellationToken.None); }
            throw new OperationCanceledException(ct);
        }
        public void Dispose() { }
    }

    private sealed class Echo : ICoachProvider
    {
        public string Name => "stub";
        public string Model => "stub";
        public bool IsLocal => true;
        public Task<CoachReply> CompleteAsync(string system, string user, CancellationToken ct) =>
            Task.FromResult(new CoachReply("1. budget", 10, 5, 5, 0));
    }
}
