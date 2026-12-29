using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace RecBox.Core.Transcription;

// ---------------------------------------------------------------------------------------------
// Live text engine choice (1.3.3 round 4b). The 1x replay of 2026-12-04 on the whisper.cpp path: the GPU idle about
// 90 % of the time, yet 683.6 ms of decode per audio second (lag p50 18.6 s, p95 64.7 s). The meeting kit's engine,
// faster-whisper (CTranslate2, int8_float16, CUDA), keeps about 2 s on the same laptop. So: when Python with
// faster-whisper and a CTranslate2 model are on the machine (and live text may use the graphics card), the live
// worker is a hidden python process that speaks the same JSON lines as RecBox.exe --live-worker (@ready, @live), so
// the same LiveLine output, echo gate, live-kit.txt and CatchUp apply unchanged. whisper.cpp (Vulkan) stays the
// fallback: when faster-whisper does not start, or crashes MaxFasterWhisperFailures times, the next worker is whisper.cpp.
// ---------------------------------------------------------------------------------------------

/// <summary>Where faster-whisper runs from: the python.exe that has faster_whisper and ctranslate2, and the CTranslate2 model folder.</summary>
public sealed record FasterWhisperPlan(string Python, string ModelDir);

public static class FasterWhisperLive
{
    public const string Compute = "int8_float16";
    /// <summary>The engine name the worker reports in @ready (live-transcript.json "runtime", replay-pc.json, the log).</summary>
    public const string Runtime = "faster-whisper CUDA " + Compute;
    public const string EnvPython = "RECBOX_FW_PYTHON";
    public const string EnvModel = "RECBOX_FW_MODEL";
    /// <summary>RECBOX_FW_OFF=1 forces whisper.cpp for live text.</summary>
    public const string EnvOff = "RECBOX_FW_OFF";
    /// <summary>The kit's model folder holds config.json, model.bin, preprocessor_config.json, tokenizer.json, vocabulary.json.</summary>
    public static readonly string[] ModelFiles = { "model.bin", "config.json", "tokenizer.json" };
    /// <summary>The kit's decode (beam 5, temperatures 0 and 0.4, no previous text, at most 160 new tokens).</summary>
    public const string Sampling = "faster-whisper beam 5, temperatures 0 and 0.4, no previous-text prompt, at most 160 new tokens";

    public static IReadOnlyList<string> PythonCandidates(Func<string, string?> env)
    {
        var list = new List<string>();
        if (env(EnvPython) is { Length: > 0 } p) list.Add(p);
        list.Add(@"E:\Programs\Python\Python312\python.exe");
        if (env("LOCALAPPDATA") is { Length: > 0 } local)
            foreach (var v in new[] { "Python312", "Python313", "Python311" })
                list.Add(Path.Combine(local, "Programs", "Python", v, "python.exe"));
        return list;
    }

    public static IReadOnlyList<string> ModelCandidates(Func<string, string?> env)
    {
        var list = new List<string>();
        if (env(EnvModel) is { Length: > 0 } m) list.Add(m);
        list.Add(@"D:\models\fw-large-v3-turbo");
        list.Add(@"E:\models\fw-large-v3-turbo");
        return list;
    }

    /// <summary>python.exe exists and its site-packages hold faster_whisper and ctranslate2 (checked by file, no process started).</summary>
    public static bool HasFasterWhisper(string python, Func<string, bool> fileExists)
    {
        var dir = Path.GetDirectoryName(python);
        if (string.IsNullOrEmpty(dir) || !fileExists(python)) return false;
        var site = Path.Combine(dir, "Lib", "site-packages");
        return fileExists(Path.Combine(site, "faster_whisper", "__init__.py")) && fileExists(Path.Combine(site, "ctranslate2", "__init__.py"));
    }

    public static bool IsModel(string dir, Func<string, bool> fileExists) => ModelFiles.All(f => fileExists(Path.Combine(dir, f)));

    /// <summary>The faster-whisper plan on this machine, or null (then live text uses whisper.cpp).</summary>
    public static FasterWhisperPlan? Find(Func<string, bool> fileExists, Func<string, string?> env)
    {
        if (env(EnvOff) is "1") return null;
        var python = PythonCandidates(env).FirstOrDefault(p => HasFasterWhisper(p, fileExists));
        var model = ModelCandidates(env).FirstOrDefault(m => IsModel(m, fileExists));
        return python is null || model is null ? null : new FasterWhisperPlan(python, model);
    }

    public static FasterWhisperPlan? FindOnThisPc()
    {
        try
        {
            var plan = Find(File.Exists, Environment.GetEnvironmentVariable);
            Log.Info(plan is null
                ? "live text engine: faster-whisper not found (python with faster_whisper and ctranslate2, and a CTranslate2 model folder); whisper.cpp"
                : $"live text engine: faster-whisper found ({plan.Python}, model {plan.ModelDir})");
            return plan;
        }
        catch (Exception ex)
        {
            Log.Warn($"live text engine: faster-whisper check failed ({ex.Message}); whisper.cpp");
            return null;
        }
    }

    /// <summary>The file holds exactly these bytes (a script changed on disk is written again before it runs).</summary>
    private static bool SameContent(string path, byte[] bytes)
    {
        try { return File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes); }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    /// <summary>
    /// Scripts of other versions older than a day are removed (one file per version would pile up in temp). The age is
    /// read again right before each delete, and a RecBox that reuses its script touches it first (see ScriptFile), so
    /// a script another version is about to run is never removed (1.3.4 round d, NOTE 5). Returns how many went.
    /// </summary>
    public static int RemoveStaleScripts(string dir, string keep, DateTime nowUtc)
    {
        var removed = 0;
        var cutoff = nowUtc.AddDays(-1);
        try
        {
            foreach (var old in Directory.EnumerateFiles(dir, "recbox-fw-*-live.py").ToList())
            {
                if (string.Equals(Path.GetFullPath(old), Path.GetFullPath(keep), StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    // the age as it is now, right before the delete (another RecBox may have touched it since the listing)
                    var info = new FileInfo(old);
                    if (!info.Exists || info.LastWriteTimeUtc >= cutoff) continue;
                    // gate 134d NOTE 3: a read-only old script would otherwise stay in temp forever
                    if (info.IsReadOnly) info.IsReadOnly = false;
                    info.Delete();
                    removed++;
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return removed;
    }

    /// <summary>The worker script, written once per content to the temp folder (name carries its hash).</summary>
    public static string ScriptFile() => ScriptFile(Path.GetTempPath());

    /// <summary>The worker script in <paramref name="dir"/> (tests use their own folder, never the real temp).</summary>
    public static string ScriptFile(string dir)
    {
        var bytes = Encoding.UTF8.GetBytes(Script);
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes))[..12];
        // the name ends in "live.py": tools/run-hidden.ps1 counts python running live.py as a speech job on the card,
        // so a replay never starts beside RecBox live text on faster-whisper
        var path = Path.Combine(dir, $"recbox-fw-{hash}-live.py");
        RemoveStaleScripts(dir, path, DateTime.UtcNow);
        if (!File.Exists(path) || !SameContent(path, bytes))
        {
            var tmp = path + "." + Environment.ProcessId + ".tmp";
            File.WriteAllBytes(tmp, bytes);
            File.Move(tmp, path, true);
        }
        else
        {
            // reused: its age restarts, so another version's clean-up (older than a day) never removes it before python opens it
            try { File.SetLastWriteTimeUtc(path, DateTime.UtcNow); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        return path;
    }

    /// <summary>
    /// The hidden python worker: no console window, isolated mode (-I: no user site, no PYTHON* variables), UTF-8,
    /// unbuffered, offline. It exits when RecBox closes its input or when the RecBox process (--parent) ends.
    /// ProcessLiveWorker sets normal priority and kills it on Dispose.
    /// </summary>
    public static ProcessStartInfo Launch(FasterWhisperPlan plan, LiveWorkerConfig c, string script, int parentPid)
    {
        var psi = new ProcessStartInfo(plan.Python) { UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden };
        foreach (var a in new[]
                 {
                     "-I", "-X", "utf8", "-u", script, "--model", plan.ModelDir, "--language", string.IsNullOrWhiteSpace(c.Language) ? "auto" : c.Language, "--compute", Compute,
                     "--parent", parentPid.ToString(CultureInfo.InvariantCulture),
                 })
            psi.ArgumentList.Add(a);
        psi.Environment["HF_HUB_OFFLINE"] = "1";
        return psi;
    }

    /// <summary>The CTranslate2 model folder in plain words: fw-large-v3-turbo -> "Large v3 Turbo" (the model faster-whisper really runs, never the whisper.cpp key).</summary>
    public static string ModelName(string modelDir)
    {
        var name = Path.GetFileName((modelDir ?? "").TrimEnd('\\', '/'));
        foreach (var prefix in new[] { "faster-whisper-", "fw-" })
            if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) { name = name[prefix.Length..]; break; }
        var words = name.Split(new[] { '-', '_' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(w => w.Length > 1 && w[0] is 'v' or 'V' && w[1..].All(char.IsDigit) ? w.ToLowerInvariant() : char.ToUpperInvariant(w[0]) + w[1..]);
        var s = string.Join(" ", words);
        return s.Length == 0 ? "faster-whisper" : s;
    }

    public const string Script = """
# RecBox live worker on faster-whisper (the meeting kit's engine). Protocol as RecBox.exe --live-worker:
# stdout '@ready {json}' once the model is loaded, then one '@live {json}' per request line on stdin.
import sys, os, json, time, threading, wave


def log(m):
    try:
        print(m, file=sys.stderr, flush=True)
    except Exception:
        pass


def out(tag, d):
    sys.stdout.write(tag + ' ' + json.dumps(d) + '\n')
    sys.stdout.flush()


args = sys.argv[1:]


def arg(name, default=None):
    return args[args.index(name) + 1] if name in args and args.index(name) + 1 < len(args) else default


model_dir = arg('--model')
language = arg('--language', 'auto')
compute = arg('--compute', 'int8_float16')
parent = int(arg('--parent', '0') or 0)


def watch_parent():
    # RecBox ended (even killed): this worker ends too
    try:
        import ctypes
        k = ctypes.windll.kernel32
        h = k.OpenProcess(0x00100000, False, parent)
        if h:
            k.WaitForSingleObject(h, 0xFFFFFFFF)
    except Exception as e:
        log('parent watch failed: %s' % e)
        return
    os._exit(0)


if parent and os.name == 'nt':
    threading.Thread(target=watch_parent, daemon=True).start()

# CUDA libraries pip ships (nvidia-cublas-cu12 ...) in site-packages/nvidia/*/bin
try:
    import site
    for sp in site.getsitepackages():
        nv = os.path.join(sp, 'nvidia')
        if os.path.isdir(nv):
            for sub in os.listdir(nv):
                b = os.path.join(nv, sub, 'bin')
                if os.path.isdir(b):
                    os.add_dll_directory(b)
                    os.environ['PATH'] = b + os.pathsep + os.environ.get('PATH', '')
except Exception as e:
    log('cuda library folders not added: %s' % e)

try:
    import numpy as np
    import faster_whisper
    from faster_whisper import WhisperModel
    t0 = time.perf_counter()
    model = WhisperModel(model_dir, device='cuda', compute_type=compute)
    # warm up CUDA so the first real piece does not pay for it
    list(model.transcribe(np.zeros(16000, dtype=np.float32), language='en', beam_size=1, condition_on_previous_text=False)[0])
    log('faster-whisper %s: model %s on CUDA (%s) loaded in %.1f s' % (getattr(faster_whisper, '__version__', '?'), model_dir, compute, time.perf_counter() - t0))
except Exception as e:
    out('@ready', {'ok': False, 'error': 'faster-whisper could not load on CUDA: %s: %s' % (type(e).__name__, e)})
    sys.exit(2)

# encode wall time per piece: faster-whisper calls self.encode once per window (detection and decode); this sums it
enc_ms = [0.0]
_encode0 = model.encode
def _timed_encode(features, *args, **kwargs):
    te = time.perf_counter()
    try:
        return _encode0(features, *args, **kwargs)
    finally:
        enc_ms[0] += (time.perf_counter() - te) * 1000
model.encode = _timed_encode

out('@ready', {'ok': True, 'runtime': 'faster-whisper CUDA ' + compute, 'device': 'CUDA device 0 (faster-whisper)'})


def read(path):
    try:
        with wave.open(path, 'rb') as w:
            if w.getframerate() == 16000 and w.getnchannels() == 1 and w.getsampwidth() == 2:
                return np.frombuffer(w.readframes(w.getnframes()), dtype='<i2').astype(np.float32) / 32768.0
    except Exception:
        pass
    return faster_whisper.decode_audio(path, sampling_rate=16000)


def candidates(spec):
    s = (spec or 'auto').strip().lower()
    if s in ('', 'auto'):
        return None
    parts = [p.strip() for p in s.replace('+', ',').split(',') if p.strip()]
    return parts or None


def handle(req):
    rid = req.get('id', 0)
    reply = {'id': rid, 'ok': False, 'ms': 0, 'segments': []}
    t0 = time.perf_counter()
    secs = 0.0
    read_ms = detect_ms = decode_ms = encode_ms = fallbacks = 0
    try:
        audio = read(req.get('input', ''))
        secs = len(audio) / 16000.0
        read_ms = int((time.perf_counter() - t0) * 1000)
        cands = candidates(req.get('language') or language)
        lang = cands[0] if cands and len(cands) == 1 else None
        if req.get('detect') or lang is None:
            td = time.perf_counter()
            _, info = model.transcribe(audio, language=None, beam_size=1, condition_on_previous_text=False)
            probs = list(getattr(info, 'all_language_probs', None) or [(info.language, info.language_probability)])
            reply['detected'] = info.language
            reply['languageProbability'] = float(info.language_probability)
            if lang is None:
                inset = [(l, p) for l, p in probs if not cands or l in cands]
                lang = max(inset, key=lambda x: x[1])[0] if inset else (cands[0] if cands else info.language)
            detect_ms = int((time.perf_counter() - td) * 1000)
        reply['language'] = lang
        enc_ms[0] = 0.0
        tc = time.perf_counter()
        segs, _ = model.transcribe(audio, language=lang, task='translate' if req.get('translate') else 'transcribe',
                                   beam_size=5, temperature=[0.0, 0.4], condition_on_previous_text=False,
                                   max_new_tokens=160, no_speech_threshold=0.6, log_prob_threshold=-1.0,
                                   compression_ratio_threshold=2.4, vad_filter=False)
        segs = list(segs)
        reply['segments'] = [{'start': float(s.start), 'end': float(s.end), 'text': s.text,
                              'noSpeech': float(s.no_speech_prob), 'avgLogprob': float(s.avg_logprob)} for s in segs]
        encode_ms = int(enc_ms[0])
        decode_ms = max(0, int((time.perf_counter() - tc) * 1000) - encode_ms)
        # a segment decoded above temperature 0 took a temperature fallback (temperatures 0 and 0.4: one extra decode)
        fallbacks = sum(1 for s in segs if float(getattr(s, 'temperature', 0.0) or 0.0) > 0.0)
        reply['ok'] = True
    except Exception as e:
        reply['error'] = '%s: %s' % (type(e).__name__, e)
    ms = int((time.perf_counter() - t0) * 1000)
    reply['ms'] = ms
    log('live piece %s: %.1f s audio, %d ms (%d ms per audio second): read %d ms, language detection %d ms, setup 0 ms, encode %d ms, decode %d ms, temperature fallbacks %d, full-window retry 0 ms; faster-whisper beam 5, temperatures 0 and 0.4, no previous-text prompt, at most 160 new tokens'
        % (rid, secs, ms, (ms / secs) if secs > 0 else 0, read_ms, detect_ms, encode_ms, decode_ms, fallbacks))
    return reply


while True:
    line = sys.stdin.readline()
    if not line:
        break
    line = line.strip()
    if not line:
        continue
    try:
        req = json.loads(line)
    except Exception:
        continue
    out('@live', handle(req))
log('faster-whisper live worker: input closed, done')
""";
}

/// <summary>
/// One line per live piece in the whisper.cpp worker log: where the decode time goes. whisper.cpp (Whisper.net) does not
/// split encode from decode, so it says encode+decode; the faster-whisper worker writes encode and decode apart, plus
/// its temperature fallback count.
/// </summary>
public static class LivePieceTiming
{
    public static double PerAudioSecond(long ms, double seconds) => seconds > 0 ? ms / seconds : 0;

    public static string Format(int id, double seconds, long totalMs, long readMs, long detectMs, long setupMs, long decodeMs, long retryMs, string sampling) =>
        string.Create(CultureInfo.InvariantCulture,
            $"live piece {id}: {seconds:0.0} s audio, {totalMs} ms ({PerAudioSecond(totalMs, seconds):0} ms per audio second): read {readMs} ms, " +
            $"language detection {detectMs} ms, setup {setupMs} ms, encode+decode {decodeMs} ms, full-window retry {retryMs} ms; {sampling}");
}

/// <summary>
/// Picks the live engine at every worker start: faster-whisper while it is on the machine and has not failed, else
/// whisper.cpp. A faster-whisper start that fails turns it off for this RecBox process; MaxFasterWhisperFailures
/// crashes too (never the same failing engine again and again).
/// </summary>
public sealed class LiveEngines
{
    public const int MaxFasterWhisperFailures = 2;
    private readonly Lazy<FasterWhisperPlan?> _plan;
    private int _failures;

    public LiveEngines(Func<FasterWhisperPlan?> find, Func<LiveWorkerConfig, ILiveWorker> whisperCpp, Func<FasterWhisperPlan, LiveWorkerConfig, ILiveWorker> fasterWhisper)
    {
        _plan = new Lazy<FasterWhisperPlan?>(find);
        WhisperCpp = whisperCpp;
        FasterWhisper = fasterWhisper;
    }

    public static LiveEngines Default { get; } = new(
        FasterWhisperLive.FindOnThisPc,
        c => new ProcessLiveWorker(c),
        (plan, c) => new ProcessLiveWorker(c, cfg => FasterWhisperLive.Launch(plan, cfg, FasterWhisperLive.ScriptFile(), Environment.ProcessId)));

    internal Func<LiveWorkerConfig, ILiveWorker> WhisperCpp { get; }
    internal Func<FasterWhisperPlan, LiveWorkerConfig, ILiveWorker> FasterWhisper { get; }

    public int Failures => Volatile.Read(ref _failures);

    /// <summary>faster-whisper is CUDA only: a worker meant for the processor (Gpu off) stays on whisper.cpp.</summary>
    public FasterWhisperPlan? PlanFor(LiveWorkerConfig c) => c.Gpu && Failures < MaxFasterWhisperFailures ? _plan.Value : null;

    public ILiveWorker Create(LiveWorkerConfig c) => PlanFor(c) is { } plan ? new FallbackLiveWorker(this, plan, c) : WhisperCpp(c);

    internal void Failed(string why, bool off)
    {
        if (off) Volatile.Write(ref _failures, MaxFasterWhisperFailures);
        else Interlocked.Increment(ref _failures);
        Log.Warn($"live text engine: faster-whisper {why}; " +
                 (Failures >= MaxFasterWhisperFailures ? "whisper.cpp from now on" : "trying it once more on the next start"));
    }
}

/// <summary>A live worker that starts faster-whisper and falls back to whisper.cpp when it does not come up.</summary>
public sealed class FallbackLiveWorker : ILiveWorker
{
    private readonly LiveEngines _engines;
    private readonly FasterWhisperPlan _plan;
    private readonly LiveWorkerConfig _config;
    private ILiveWorker? _inner;
    private bool _onFasterWhisper;

    public FallbackLiveWorker(LiveEngines engines, FasterWhisperPlan plan, LiveWorkerConfig config)
    {
        _engines = engines;
        _plan = plan;
        _config = config;
    }

    public string? Runtime => _inner?.Runtime;
    public string? Device => _inner?.Device;
    /// <summary>True while the running engine is faster-whisper.</summary>
    public bool OnFasterWhisper => _onFasterWhisper;

    /// <summary>faster-whisper answers with ok:false in a row (CUDA out of memory after a good load) that count as a crash: whisper.cpp takes over.</summary>
    public const int MaxFailedReplies = 3;
    private int _failedReplies;
    private TimeSpan _startTimeout = TimeSpan.FromMinutes(2);

    /// <summary>The faster-whisper model while it runs ("Large v3 Turbo" for fw-large-v3-turbo), null on whisper.cpp.</summary>
    public string? RunningModelName => _onFasterWhisper ? FasterWhisperLive.ModelName(_plan.ModelDir) : null;

    /// <summary>The faster-whisper model this worker loads first: the loading status names it, not the whisper.cpp model.</summary>
    public string PlannedModelName => FasterWhisperLive.ModelName(_plan.ModelDir);

    public async Task StartAsync(TimeSpan timeout, CancellationToken ct)
    {
        _startTimeout = timeout;
        ILiveWorker? fw = null;
        try
        {
            fw = _engines.FasterWhisper(_plan, _config);
            _inner = fw;
            _onFasterWhisper = true;
            await fw.StartAsync(timeout, ct);
            Log.Info($"live text engine: {fw.Runtime ?? FasterWhisperLive.Runtime} (model {_plan.ModelDir}, {_plan.Python}); whisper.cpp ({_config.ModelKey}) is the fallback");
            return;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (LiveWorkerCrashedException ex) when (WorkerStop.Interrupted(ex.ExitCode))
        {
            // ended from outside: faster-whisper did not fail, the transcriber starts it again
            try { fw?.Dispose(); } catch { }
            _inner = null;
            _onFasterWhisper = false;
            throw;
        }
        catch (Exception ex)
        {
            _engines.Failed($"did not start ({ex.Message})", off: true);
            try { fw?.Dispose(); } catch { }
            _inner = null;
            _onFasterWhisper = false;
        }
        var cpp = _engines.WhisperCpp(_config);
        _inner = cpp;
        await cpp.StartAsync(timeout, ct);
        Log.Info($"live text engine: whisper.cpp {cpp.Runtime ?? "unknown"} (model {_config.ModelKey})");
    }

    public async Task<LiveReply> TranscribeAsync(LiveRequest request, TimeSpan timeout, CancellationToken ct)
    {
        while (true)
        {
            var inner = _inner ?? throw new InvalidOperationException("live worker not started");
            var onFw = _onFasterWhisper;
            LiveReply reply;
            try
            {
                reply = await inner.TranscribeAsync(request, timeout, ct);
            }
            catch (LiveWorkerCrashedException ex) when (onFw && !WorkerStop.Interrupted(ex.ExitCode))
            {
                _engines.Failed($"crashed ({ex.Message})", off: false);
                throw;
            }
            if (!onFw) return reply;
            if (reply.Ok)
            {
                _failedReplies = 0;
                return reply;
            }
            _failedReplies++;
            Log.Warn($"live text engine: faster-whisper piece {request.Id} failed ({_failedReplies} in a row): {reply.Error}");
            // never skipped: the failed piece goes again, to faster-whisper until MaxFailedReplies, then to whisper.cpp
            if (_failedReplies >= MaxFailedReplies)
                await SwitchToWhisperCppAsync($"answered {MaxFailedReplies} pieces in a row with ok:false ({reply.Error})", ct);
        }
    }

    /// <summary>faster-whisper keeps failing every piece: counted as a crash, whisper.cpp (Vulkan on the card) runs from now on.</summary>
    private async Task SwitchToWhisperCppAsync(string why, CancellationToken ct)
    {
        _engines.Failed(why, off: true);
        try { _inner?.Dispose(); } catch { }
        _inner = null;
        _onFasterWhisper = false;
        _failedReplies = 0;
        var cpp = _engines.WhisperCpp(_config);
        _inner = cpp;
        await cpp.StartAsync(_startTimeout, ct);
        Log.Info($"live text engine: whisper.cpp {cpp.Runtime ?? "unknown"} (model {_config.ModelKey}) took over from faster-whisper");
    }

    public void Dispose()
    {
        try { _inner?.Dispose(); } catch { }
    }
}
