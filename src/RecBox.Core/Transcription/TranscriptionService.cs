using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using RecBox.Core.Audio;
using RecBox.Core.Session;
using RecBox.Core.Settings;
using Whisper.net;
using Whisper.net.Ggml;
using Whisper.net.LibraryLoader;

namespace RecBox.Core.Transcription;

public sealed record WhisperModelInfo(string Key, string Name, string Detail, GgmlType Type, QuantizationType Quant, long ApproxBytes)
{
    public string FileName => $"ggml-{Key}.bin";
    public string Path => System.IO.Path.Combine(AppPaths.ModelsDir, FileName);
    public bool IsPresent => File.Exists(Path);
    /// <summary>The name shown on screen, in the interface language (model names stay as they are).</summary>
    public string Label => Loc.Has($"model_{Key}") ? Loc.T($"model_{Key}") : Name;
    /// <summary>The detail line shown on screen, in the interface language.</summary>
    public string Info => Loc.Has($"model_{Key}_detail") ? Loc.T($"model_{Key}_detail") : Detail;
}

public static class WhisperModels
{
    public const string AutoKey = "auto";

    /// <summary>Real models, smallest first (the order Auto steps down through).</summary>
    public static readonly IReadOnlyList<WhisperModelInfo> All = new[]
    {
        new WhisperModelInfo("tiny", "Tiny", "Fastest. 31 MB download, for older laptops and live text", GgmlType.Tiny, QuantizationType.Q5_1, 32_152_673),
        new WhisperModelInfo("base", "Base", "Fast. 60 MB download, runs on any PC", GgmlType.Base, QuantizationType.Q5_1, 59_707_625),
        new WhisperModelInfo("small", "Small", "More accurate. 190 MB download", GgmlType.Small, QuantizationType.Q5_1, 190_085_487),
        new WhisperModelInfo("medium", "Medium", "Accurate. 539 MB download, for a fast processor", GgmlType.Medium, QuantizationType.Q5_0, 539_212_467),
        new WhisperModelInfo("large-v3-turbo", "Large v3 Turbo", "Most accurate. 574 MB download, best with a graphics card", GgmlType.LargeV3Turbo, QuantizationType.Q5_0, 574_041_195),
    };

    /// <summary>A real model by key, or null.</summary>
    public static WhisperModelInfo? Find(string? key) => All.FirstOrDefault(m => m.Key == key);

    /// <summary>Tiny and Base are English-grade only: never used for another language (or Auto) unless chosen by hand.</summary>
    public static bool EnglishOnlyGrade(WhisperModelInfo m) => m.Key is "tiny" or "base";

    /// <summary>The Settings entry "Auto": not a file, it stands for the model picked for this PC.</summary>
    public static readonly WhisperModelInfo Auto =
        new(AutoKey, "Auto (recommended)", "Picks the model for this PC: memory, graphics card, processor", GgmlType.Base, QuantizationType.Q5_1, 0);

    /// <summary>What Settings lists: Auto first, then every model.</summary>
    public static readonly IReadOnlyList<WhisperModelInfo> Choices = new[] { Auto }.Concat(All).ToArray();

    public static bool IsAuto(string? key) => string.IsNullOrEmpty(key) || key == AutoKey;

    /// <summary>A real model by key; unknown keys (and "auto") give Base.</summary>
    public static WhisperModelInfo Get(string key) => All.FirstOrDefault(m => m.Key == key) ?? All[1];

    /// <summary>A Settings entry by key (Auto or a model).</summary>
    public static WhisperModelInfo Choice(string? key) => IsAuto(key) ? Auto : Get(key!);

    public static int Rank(WhisperModelInfo m)
    {
        for (var i = 0; i < All.Count; i++) if (All[i].Key == m.Key) return i;
        return 1;
    }
}

public enum TranscriptionUse
{
    /// <summary>The full transcript after a recording.</summary>
    File,
    /// <summary>Live text while recording: has to keep up with speech.</summary>
    Live,
}

/// <summary>One display adapter as DXGI reports it.</summary>
public sealed record GpuAdapter(string Name, uint VendorId, long DedicatedBytes, long SharedBytes, bool Integrated);

/// <summary>What the PC can give transcription. Measured by HardwareProbe; tests build simulated ones.</summary>
/// <param name="Avx2">AVX, AVX2 and FMA all present (the normal whisper.cpp builds need all three).</param>
/// <param name="VulkanLoader">vulkan-1.dll is installed (a graphics driver with Vulkan support).</param>
public sealed record HardwareProfile(long TotalRam, long FreeRam, int PhysicalCores, int LogicalCores, bool Avx2, GpuAdapter? Gpu, bool VulkanLoader)
{
    public string Describe() =>
        $"{SystemInfo.Gb(TotalRam)} RAM ({SystemInfo.Gb(FreeRam)} free), {PhysicalCores} cores / {LogicalCores} threads, " +
        $"AVX2 {(Avx2 ? "yes" : "no")}, GPU {(Gpu is null ? "none" : $"{Gpu.Name} ({SystemInfo.Gb(Gpu.DedicatedBytes)} own memory{(Gpu.Integrated ? ", integrated" : "")})")}, " +
        $"Vulkan {(VulkanLoader ? "yes" : "no")}";
}

/// <summary>The model, device and thread count one transcription runs with, and why.</summary>
public sealed record ModelChoice(WhisperModelInfo Model, bool Gpu, int Threads, string Reason, string? Refusal = null);

/// <summary>Measures the PC: memory, physical cores, AVX2, the best graphics card (DXGI) and the Vulkan loader.</summary>
public static class HardwareProbe
{
    private const long Mb = 1024L * 1024;
    private static readonly Lazy<(GpuAdapter? Gpu, int Cores, bool Vulkan)> Fixed = new(() =>
    {
        var adapters = Adapters();
        var gpu = adapters.Where(a => !a.Integrated).OrderByDescending(a => a.DedicatedBytes).FirstOrDefault()
                  ?? adapters.FirstOrDefault();
        var vulkan = File.Exists(Path.Combine(Environment.SystemDirectory, "vulkan-1.dll"));
        foreach (var a in adapters)
            Log.Info($"display adapter: {a.Name}, vendor 0x{a.VendorId:X4}, {SystemInfo.Gb(a.DedicatedBytes)} own memory, " +
                     $"{SystemInfo.Gb(a.SharedBytes)} shared{(a.Integrated ? ", integrated" : "")}");
        return (gpu, PhysicalCores(), vulkan);
    });

    public static HardwareProfile Measure()
    {
        var (total, free) = SystemInfo.Memory();
        var (gpu, cores, vulkan) = Fixed.Value;
        return new HardwareProfile(total, free, cores, Environment.ProcessorCount,
            SystemInfo.Avx && SystemInfo.Avx2 && SystemInfo.Fma, gpu, vulkan);
    }

    /// <summary>
    /// An integrated GPU shares system memory and is no faster than the processor for Whisper: anything with
    /// under 1 GB of its own memory, Intel graphics other than Arc, and AMD APU graphics.
    /// </summary>
    public static bool IsIntegrated(uint vendorId, string name, long dedicatedBytes)
    {
        if (dedicatedBytes < 1024 * Mb) return true;
        if (vendorId == 0x8086 && !name.Contains("Arc", StringComparison.OrdinalIgnoreCase)) return true;
        if (vendorId == 0x1002 && System.Text.RegularExpressions.Regex.IsMatch(name,
                @"Radeon(\(TM\))?\s*(Graphics|R\d Graphics|\d{3}M\b)|Vega \d+ Graphics|\bHD \d{4}[GD]\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            return true;
        return false;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DxgiAdapterDesc1
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Description;
        public uint VendorId, DeviceId, SubSysId, Revision;
        public nuint DedicatedVideoMemory, DedicatedSystemMemory, SharedSystemMemory;
        public uint LuidLow;
        public int LuidHigh;
        public uint Flags;
    }

    [DllImport("dxgi.dll")]
    private static extern int CreateDXGIFactory1(ref Guid riid, out IntPtr factory);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int EnumAdapters1Fn(IntPtr self, uint index, out IntPtr adapter);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetDesc1Fn(IntPtr self, out DxgiAdapterDesc1 desc);

    private static T Slot<T>(IntPtr com, int index) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(com), index * IntPtr.Size));

    /// <summary>Hardware display adapters (software renderers skipped); empty when DXGI is unavailable.</summary>
    public static IReadOnlyList<GpuAdapter> Adapters()
    {
        var list = new List<GpuAdapter>();
        try
        {
            var iid = new Guid("770aae78-f26f-4dba-a829-253c83d1b387"); // IDXGIFactory1
            if (CreateDXGIFactory1(ref iid, out var factory) < 0 || factory == IntPtr.Zero) return list;
            try
            {
                var enumAdapters = Slot<EnumAdapters1Fn>(factory, 12); // IUnknown 3 + IDXGIObject 4 + IDXGIFactory 5
                for (uint i = 0; i < 16; i++)
                {
                    if (enumAdapters(factory, i, out var adapter) < 0 || adapter == IntPtr.Zero) break;
                    try
                    {
                        if (Slot<GetDesc1Fn>(adapter, 10)(adapter, out var d) < 0) continue; // IUnknown 3 + IDXGIObject 4 + IDXGIAdapter 3
                        if ((d.Flags & 2) != 0 || d.VendorId == 0x1414) continue; // software adapter (Microsoft Basic Render)
                        var name = (d.Description ?? "").Trim();
                        var dedicated = (long)d.DedicatedVideoMemory;
                        list.Add(new GpuAdapter(name, d.VendorId, dedicated, (long)d.SharedSystemMemory, IsIntegrated(d.VendorId, name, dedicated)));
                    }
                    finally
                    {
                        Marshal.Release(adapter);
                    }
                }
            }
            finally
            {
                Marshal.Release(factory);
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"could not list display adapters (DXGI): {ex.Message}");
        }
        return list;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetLogicalProcessorInformation(IntPtr buffer, ref uint length);

    /// <summary>Physical cores (not hyper-threads); the logical count when Windows does not say.</summary>
    public static int PhysicalCores()
    {
        try
        {
            uint len = 0;
            GetLogicalProcessorInformation(IntPtr.Zero, ref len);
            if (len == 0) return Environment.ProcessorCount;
            var buf = Marshal.AllocHGlobal((int)len);
            try
            {
                if (!GetLogicalProcessorInformation(buf, ref len)) return Environment.ProcessorCount;
                var size = IntPtr.Size == 8 ? 32 : 24; // SYSTEM_LOGICAL_PROCESSOR_INFORMATION
                var cores = 0;
                for (var off = 0; off + size <= len; off += size)
                    if (Marshal.ReadInt32(buf, off + IntPtr.Size) == 0) cores++; // RelationProcessorCore
                return cores > 0 ? cores : Environment.ProcessorCount;
            }
            finally
            {
                Marshal.FreeHGlobal(buf);
            }
        }
        catch
        {
            return Environment.ProcessorCount;
        }
    }
}

/// <summary>Whether the graphics card has room for a model: its own memory, not shared system memory.</summary>
public static class GpuFit
{
    private const long Mb = 1024L * 1024;

    /// <summary>Kept free for Windows and the display (the desktop compositor alone takes 200-400 MB).</summary>
    public const long HeadroomBytes = 512 * Mb;

    /// <summary>
    /// Model weights plus whisper.cpp compute buffers and the beam-5 KV cache on Vulkan, rounded up. Turbo on the
    /// 2026-11-19 replay (worker.log): 573 MB of weights, about 450 MB of KV cache and compute buffers per decoder
    /// state. Turbo has 4 decoder layers, so it needs less than Medium. The others are estimates.
    /// </summary>
    public static long NeedBytes(WhisperModelInfo m) => m.Key switch
    {
        "tiny" => 300 * Mb,
        "base" => 450 * Mb,
        "small" => 900 * Mb,
        "medium" => 1400 * Mb,
        "large-v3-turbo" => 1300 * Mb,
        _ => 1800 * Mb,
    };

    public static (bool Use, string Why) Check(HardwareProfile hw, WhisperModelInfo model, bool allowed)
    {
        if (!allowed) return (false, Loc.T("gf_off"));
        if (!hw.Avx2) return (false, Loc.T("gf_no_avx2"));
        if (hw.Gpu is not { } gpu) return (false, Loc.T("gf_none"));
        if (gpu.Integrated) return (false, Loc.F("gf_integrated", gpu.Name));
        if (!hw.VulkanLoader) return (false, Loc.T("gf_no_vulkan"));
        var need = NeedBytes(model) + HeadroomBytes;
        if (gpu.DedicatedBytes < need)
            return (false, Loc.F("gf_small", gpu.Name, SystemInfo.Gb(gpu.DedicatedBytes), model.Name, SystemInfo.Gb(need)));
        return (true, Loc.F("gf_ok", gpu.Name, SystemInfo.Gb(gpu.DedicatedBytes)));
    }
}

/// <summary>
/// Picks the model for this PC ("Auto") and the device and threads for any model: Large v3 Turbo on a graphics card
/// it fits (the discrete one, never integrated graphics), otherwise the best the processor runs. Tiny and Base only when the language is fixed to English: they are not good enough for Vietnamese.
/// Falling behind is handled by catching up (CatchUp), never by a smaller model.
/// </summary>
public static class ModelPicker
{
    private const long Gb = 1024L * 1024 * 1024;

    /// <summary>The smallest model Auto ever picks for a language other than English (and for Auto).</summary>
    public const string Floor = "small";

    /// <summary>Physical cores minus one, so the capture threads always have a core.</summary>
    public static int Threads(int physicalCores) => Math.Max(1, physicalCores - 1);

    public static bool EnglishOnly(string? language) => language?.Trim().ToLowerInvariant() == "en";

    public static ModelChoice Pick(HardwareProfile hw, TranscriptionUse use, bool gpuAllowed, string? language = null)
    {
        var @base = WhisperModels.Get("base");
        var small = WhisperModels.Get("small");
        var medium = WhisperModels.Get("medium");
        var turbo = WhisperModels.Get("large-v3-turbo");
        var english = EnglishOnly(language);
        var light = english ? @base : small;
        var total = hw.TotalRam > 0 ? hw.TotalRam : 8 * Gb;
        var free = hw.FreeRam > 0 ? hw.FreeRam : total / 2;

        WhisperModelInfo model;
        string why;
        if (!hw.Avx2)
        {
            model = light;
            why = Loc.T("mp_no_avx2") + (english ? "" : "; " + Loc.T("mp_small_floor"));
        }
        else if (total < 6 * Gb || free < 3 * Gb / 2)
        {
            model = light;
            why = Loc.F("mp_ram", SystemInfo.Gb(total), SystemInfo.Gb(free));
        }
        else if (GpuFit.Check(hw, turbo, gpuAllowed).Use)
        {
            model = turbo;
            why = Loc.F("mp_gpu_room", hw.Gpu!.Name);
        }
        // no Medium-on-card branch: Medium needs more card memory than Large v3 Turbo, so a card without room for Turbo has none for Medium
        else if (use == TranscriptionUse.File)
        {
            var strong = hw.PhysicalCores >= 4 && total >= 8 * Gb;
            model = strong ? turbo : light;
            why = strong
                ? Loc.F("mp_cores_strong", hw.PhysicalCores, SystemInfo.Gb(total))
                : Loc.F("mp_cores", hw.PhysicalCores, SystemInfo.Gb(total));
        }
        else if (hw.PhysicalCores >= 8 && total >= 16 * Gb)
        {
            model = medium;
            why = Loc.F("mp_cores_medium", hw.PhysicalCores);
        }
        else
        {
            model = light;
            why = Loc.F("mp_cores_light", hw.PhysicalCores, light.Name);
        }

        var floor = english ? "tiny" : Floor;
        while (hw.FreeRam > 0 && MemoryGuard.RequiredBytes(model.ApproxBytes) > hw.FreeRam && model.Key != floor)
        {
            model = WhisperModels.All[WhisperModels.Rank(model) - 1];
            why += "; " + Loc.F("mp_stepped", model.Name);
        }
        var refusal = MemoryGuard.Refusal(model.Name, model.ApproxBytes, hw.FreeRam);
        return Make(hw, model, gpuAllowed, Loc.F("mp_auto_picked", model.Name, Loc.T(use == TranscriptionUse.Live ? "mp_for_live" : "mp_for_transcript"), why), refusal);
    }

    /// <summary>
    /// The model a transcription runs with: the one chosen in Settings, or the Auto pick. When the Auto pick is
    /// not downloaded, a smaller downloaded one is used; never a larger one (Auto stays in the PC's tier), so with
    /// nothing smaller on disk the pick itself comes back and the caller downloads it or reports it missing.
    /// For the full transcript, a graphics card measured without a processor speed for the same model runs the
    /// processor once, so GpuSpeed has the baseline to compare against.
    /// </summary>
    public static ModelChoice Plan(AppSettings settings, HardwareProfile hw, TranscriptionUse use, Func<WhisperModelInfo, bool>? present = null,
        string? language = null, double audioSeconds = 0)
    {
        present ??= m => m.IsPresent;
        language ??= settings.Language;
        ModelChoice choice;
        if (!WhisperModels.IsAuto(settings.WhisperModel))
        {
            var chosen = WhisperModels.Get(settings.WhisperModel);
            choice = Make(hw, chosen, settings.UseGpu, Loc.F("mp_chosen", chosen.Name), null);
        }
        else
        {
            var pick = Pick(hw, use, settings.UseGpu, language);
            choice = pick;
            if (!present(pick.Model))
            {
                var floor = EnglishOnly(language) ? 0 : WhisperModels.Rank(WhisperModels.Get(Floor));
                for (var i = WhisperModels.Rank(pick.Model) - 1; i >= floor; i--)
                {
                    var m = WhisperModels.All[i];
                    if (!present(m)) continue;
                    choice = Make(hw, m, settings.UseGpu, $"{pick.Reason}; {Loc.F("mp_not_downloaded", pick.Model.Name, m.Name)}", null);
                    break;
                }
            }
        }

        if (use == TranscriptionUse.File && choice.Gpu && GpuSpeed.NeedsCpuBaseline(settings, choice.Model.Key) && GpuSpeed.BaselineFits(audioSeconds))
            choice = choice with
            {
                Gpu = false,
                Reason = $"{choice.Reason}; {Loc.F("mp_cpu_baseline", choice.Model.Name)}",
            };
        return choice;
    }

    private static ModelChoice Make(HardwareProfile hw, WhisperModelInfo model, bool gpuAllowed, string why, string? refusal)
    {
        var (gpu, gpuWhy) = GpuFit.Check(hw, model, gpuAllowed);
        var threads = Threads(hw.PhysicalCores);
        return new ModelChoice(model, gpu, threads,
            $"{why}; {Loc.T(gpu ? "mp_on_gpu" : "mp_on_cpu")}: {gpuWhy}; {Loc.F("mp_threads", threads, hw.PhysicalCores)}", refusal);
    }
}

/// <summary>Remembers how fast each runtime transcribed, so a graphics card slower than the processor is turned off.</summary>
public static class GpuSpeed
{
    /// <summary>
    /// True when the graphics card has a measured speed for this model but the processor has none: without that
    /// baseline "slower than the processor" can never be decided, so the next full transcript runs on the processor once.
    /// </summary>
    /// <summary>
    /// The processor baseline runs only on a recording up to this long (1.3.1): the 72-minute meeting of 2026-12-01 ran
    /// on 13 processor threads for the baseline and was lost when the window closed. Longer ones stay on the card; the
    /// baseline waits for a short recording.
    /// </summary>
    public const double CpuBaselineMaxSeconds = 600;

    /// <summary>
    /// True when a recording of this length may run the processor baseline. A length of 0 (unknown) never does:
    /// an unread length must not send a 72-minute meeting to the processor.
    /// </summary>
    public static bool BaselineFits(double audioSeconds) => audioSeconds > 0 && audioSeconds <= CpuBaselineMaxSeconds;

    public static bool NeedsCpuBaseline(AppSettings settings, string model) =>
        settings.Speeds.ContainsKey($"gpu:{model}") && !settings.Speeds.ContainsKey($"cpu:{model}");

    /// <summary>
    /// Stores the speed (seconds of audio per second of work) of a finished transcript and returns why the graphics
    /// card should be turned off, or null: it is turned off when it was slower than the processor with the same model.
    /// </summary>
    public static string? Record(AppSettings settings, string? runtime, string model, double audioSeconds, double wallSeconds)
    {
        if (audioSeconds <= 0 || wallSeconds <= 0 || string.IsNullOrEmpty(runtime)) return null;
        var onGpu = runtime == nameof(RuntimeLibrary.Vulkan);
        var speed = Math.Round(audioSeconds / wallSeconds, 2);
        settings.Speeds[$"{(onGpu ? "gpu" : "cpu")}:{model}"] = speed;
        if (settings.Speeds.TryGetValue($"gpu:{model}", out var gpu) && settings.Speeds.TryGetValue($"cpu:{model}", out var cpu) && gpu < cpu)
            return Loc.F("gs_slower", model, gpu, cpu);
        return null;
    }
}

public sealed record TranscriptLine(TimeSpan Start, TimeSpan End, string Speaker, string Text, bool Echo = false);

/// <summary>
/// Optional local speech-to-text with Whisper (whisper.cpp through Whisper.net).
/// Recording never depends on this: no model, no native runtime or a failed load only sets a status.
/// </summary>
public static class TranscriptionService
{
    public static async Task DownloadAsync(WhisperModelInfo model, IProgress<double>? progress, CancellationToken ct)
    {
        Directory.CreateDirectory(AppPaths.ModelsDir);
        var tmp = model.Path + ".download";
        Log.Info($"downloading whisper model {model.Key}");
        await using (var src = await WhisperGgmlDownloader.Default.GetGgmlModelAsync(model.Type, model.Quant, ct))
        await using (var dst = File.Create(tmp))
        {
            var buf = new byte[1 << 16];
            long total = 0;
            int n;
            while ((n = await src.ReadAsync(buf, ct)) > 0)
            {
                await dst.WriteAsync(buf.AsMemory(0, n), ct);
                total += n;
                progress?.Report(Math.Min(1.0, (double)total / model.ApproxBytes));
            }
        }
        File.Move(tmp, model.Path, overwrite: true);
        progress?.Report(1.0);
        Log.Info($"whisper model {model.Key} saved to {model.Path} ({new FileInfo(model.Path).Length} bytes)");
    }

    /// <summary>
    /// Transcribes each track of a saved session in the worker process and writes transcript.md / transcript.srt
    /// next to it. A worker that crashes (native whisper.cpp) only ends that worker: the transcript is "failed"
    /// with its exit code and the reason. A failed GPU (Vulkan) attempt is retried once on the CPU and the
    /// result says so (GpuFailed), so the caller can remember it (GpuCard). A worker ended from outside (Windows restarting,
    /// RecBox closing) is no failure: no retry, the transcript is "interrupted" and resumes at the next start.
    /// </summary>
    /// <param name="language">The language chosen at Stop (the live screen's picker, or what live text detected); null: Settings.</param>
    public static async Task<TranscriptInfo> TranscribeSessionAsync(string dir, SessionManifest manifest, AppSettings settings,
        IProgress<string>? progress, CancellationToken ct, WorkerRunner? runner = null, HardwareProfile? hardware = null, string? language = null,
        double? partSeconds = null, IProgress<double>? fraction = null)
    {
        runner ??= WorkerRunner.Default;
        hardware ??= HardwareProbe.Measure();
        // a save cut short while encoding left *.opus.tmp / *.flac.tmp: the folder's own files are complete without them
        SessionFinalizer.RemoveStrayTemp(dir);
        var setting = string.IsNullOrWhiteSpace(settings.Language) ? Languages.Auto : settings.Language;
        var spec = string.IsNullOrWhiteSpace(language) ? setting : language!;
        if (Unfinished.ContainsKey(Path.GetFullPath(dir))) Unfinished[Path.GetFullPath(dir)] = spec;
        var choice = ModelPicker.Plan(settings, hardware, TranscriptionUse.File, language: spec, audioSeconds: AudioSeconds(dir, manifest));
        var model = choice.Model;
        Log.Info($"session {manifest.Id}: model choice: {choice.Reason} | {hardware.Describe()} | language {spec} (setting {setting})");
        var info = new TranscriptInfo
        {
            Status = "pending",
            Model = model.Key,
            Mode = settings.WhisperTranslates ? "translate-to-english" : "transcribe",
            Language = spec,
            LanguageSetting = setting,
        };

        if (!model.IsPresent)
        {
            info.Status = "model-missing";
            info.Error = Loc.F("txe_model_missing", model.Name);
            return Save(dir, manifest, info);
        }

        var modelBytes = new FileInfo(model.Path).Length;
        var (_, free) = SystemInfo.Memory();
        if ((choice.Refusal ?? MemoryGuard.Refusal(model.Name, modelBytes, free, MemoryGuard.Smaller(model.Key))) is { } refusal)
        {
            Log.Warn($"session {manifest.Id}: transcription refused: {refusal}");
            info.Status = "failed";
            info.Error = refusal;
            return Save(dir, manifest, info);
        }

        var sw = Stopwatch.StartNew();
        var lines = new List<TranscriptLine>();
        var temp = new List<string>();
        var output = Path.Combine(dir, "transcript.worker-tmp.json");
        temp.Add(output);
        // cut audio a killed or crashed earlier run left behind (its finally never ran): the checkpoint holds what it did
        foreach (var stale in Directory.EnumerateFiles(dir, "*.whisper-tmp.wav"))
        {
            try { File.Delete(stale); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        try
        {
            var inputs = new List<string>();
            var speakers = new List<string>();
            var names = new List<string>();
            // a silent track (peak at or below -70 dB: the room meeting's speaker.wav at -180 dB) is never decoded,
            // unless every track is silent (then the filters decide)
            var silent = manifest.Sources.Where(t => TrackLevel.FileIsSilent(Path.Combine(dir, t.SpeechFile ?? t.File))).ToList();
            if (silent.Count == manifest.Sources.Count) silent.Clear();
            foreach (var track in manifest.Sources)
            {
                ct.ThrowIfCancellationRequested();
                if (silent.Contains(track))
                {
                    Log.Info($"session {manifest.Id}: {track.Kind} track is silent (peak <= {TrackLevel.SilentPeakDb} dB), skipped");
                    continue;
                }
                var input = track.SpeechFile is not null ? Path.Combine(dir, track.SpeechFile) : null;
                if (input is null || !File.Exists(input))
                {
                    input = Path.Combine(dir, $"{track.Kind}.whisper-tmp.wav");
                    progress?.Report(Loc.T("tx_preparing"));
                    SessionFinalizer.WriteSpeechCopy(Path.Combine(dir, track.File), input);
                    temp.Add(input);
                }
                inputs.Add(input);
                speakers.Add(track.Kind == "mic" ? "You" : "Others");
                names.Add(track.Kind == "mic" ? Loc.T("tx_track_mic") : Loc.T("tx_track_speaker"));
            }

            var trackProgress = new Progress<int>(n =>
            {
                if (n >= 1 && n <= names.Count) progress?.Report(Loc.F("tx_transcribing", names[n - 1]));
                // one track: nothing to count until it is done (the bar stays a moving bar)
                if (n >= 1 && n <= names.Count && names.Count > 1) fraction?.Report((double)(n - 1) / names.Count);
            });
            var gpu = choice.Gpu;
            Log.Info($"session {manifest.Id}: transcription start, model {model.Key}, {(gpu ? "GPU (Vulkan) first" : "CPU")}, " +
                     $"{choice.Threads} thread(s), {inputs.Count} track(s), runtime order {string.Join(" -> ", RuntimePicker.ForThisPc(gpu))}");
            var vad = SileroModel.IsPresent ? SileroModel.Path : null;
            if (vad is null) Log.Warn($"session {manifest.Id}: no Silero model, speech is found by loudness");
            WorkerRequest Request(bool useGpu) => new(model.Path, inputs, output, useGpu,
                spec, settings.WhisperTranslates, choice.Threads, vad);

            // one worker run; a failed graphics card is retried once on the processor, which then runs the rest
            async Task<WorkerOutcome> Run(Func<bool, WorkerRequest> make, IProgress<int>? prog)
            {
                var o = await runner.RunAsync(make(gpu), prog, ct);
                if (gpu && !o.Ok && !o.Interrupted && o.ExitCode != WorkerExit.NoMemory)
                {
                    Log.Warn($"session {manifest.Id}: GPU attempt failed ({o.Reason}); retrying once on the CPU");
                    if (!WorkerStop.NeverStarted(o.ExitCode))
                    {
                        info.GpuFailed = true;
                        info.RuntimeNote = Loc.F("gpu_tx_failed", o.Reason);
                        progress?.Report(Loc.T("tx_gpu_failed"));
                    }
                    gpu = false;
                    o = await runner.RunAsync(make(false), prog, ct);
                }
                else if (gpu && o.Ok && o.Result!.Runtime is { } loaded && loaded != nameof(RuntimeLibrary.Vulkan))
                {
                    Log.Warn($"session {manifest.Id}: Vulkan did not load, whisper used {loaded}");
                    info.GpuFailed = true;
                    info.RuntimeNote = Loc.F("gpu_tx_unavailable", loaded);
                }
                return o;
            }

            static IEnumerable<WorkerSegment> Shift(IEnumerable<WorkerSegment>? segs, double by)
            {
                foreach (var s in segs ?? Enumerable.Empty<WorkerSegment>())
                {
                    s.Start += by;
                    s.End += by;
                    yield return s;
                }
            }

            // a piece of a track for one run; length unknown: the whole track
            string Piece(TranscriptParts.Part p, int window, double start, double seconds)
            {
                if (seconds <= 0 && start <= 0) return inputs[p.Track];
                var f = Path.Combine(dir, $"part-{p.Track}-{p.Index}{(window > 0 ? $"-{window}" : "")}.whisper-tmp.wav");
                TranscriptParts.Cut(inputs[p.Track], start, seconds, f);
                temp.Add(f);
                return f;
            }

            var partLength = partSeconds ?? TranscriptParts.PartSeconds;

            // long recording or mixed set: parts with a checkpoint (resumed after a close, never from zero); a mixed set
            // decodes each 30 s window once per language and keeps the higher avg_logprob (LanguagePick)
            async Task<(WorkerOutcome? Failed, WorkerOutcome? Last, WorkerResult? Result)> RunPartsAsync(List<TranscriptParts.Part> plan)
            {
                var set = TranscriptParts.MixedSet(spec);
                var cp = TranscriptCheckpoint.Load(dir, model.Key, spec, inputs.Count, partLength)
                         ?? new TranscriptCheckpoint { Model = model.Key, Language = spec, Tracks = inputs.Count, PartSeconds = partLength };
                var already = plan.Count(p => cp.Done.ContainsKey(TranscriptCheckpoint.Key(p.Track, p.Index)));
                if (already > 0)
                {
                    Log.Info($"session {manifest.Id}: resuming the transcript, {already} of {plan.Count} part(s) already done");
                    progress?.Report(Loc.F("tx_resumed", already, plan.Count));
                }
                WorkerOutcome? last = null;
                var doneParts = already;
                fraction?.Report((double)doneParts / plan.Count);
                for (var i = 0; i < plan.Count; i++)
                {
                    var p = plan[i];
                    var key = TranscriptCheckpoint.Key(p.Track, p.Index);
                    if (cp.Done.ContainsKey(key)) continue;
                    ct.ThrowIfCancellationRequested();
                    progress?.Report(Loc.F("tx_part", i + 1, plan.Count));
                    var segs = new List<WorkerSegment>();
                    if (set is null)
                    {
                        var file = Piece(p, 0, p.Start, p.Seconds);
                        var lang = cp.Detected ?? spec;
                        var o = await Run(g => new WorkerRequest(model.Path, new[] { file }, output, g, lang, settings.WhisperTranslates, choice.Threads, vad), null);
                        if (!o.Ok) return (o, null, null);
                        last = o;
                        if (Languages.IsAuto(spec) && cp.Detected is null && o.Result!.Language is { Length: > 0 } det && !Languages.IsAuto(det))
                            cp.Detected = det;
                        segs.AddRange(Shift(o.Result!.Tracks.FirstOrDefault(), p.Start));
                    }
                    else
                    {
                        var windows = TranscriptParts.Windows(p);
                        var files = windows.Select((w, k) => Piece(p, k + 1, p.Start + w.Start, w.Seconds)).ToList();
                        // every window in the language that won most windows so far; only a window that decode is not
                        // sure of (LanguagePick.Sure) is decoded in the other checked languages too, so a meeting held
                        // mostly in one language costs about one decode, not one per checked language
                        var order = LanguagePick.Order(set, cp.Picked.Values);
                        var candidates = windows.Select(_ => new List<LanguagePick.Candidate>()).ToList();
                        var todo = Enumerable.Range(0, windows.Count).ToList();
                        foreach (var lang in order)
                        {
                            if (todo.Count == 0) break;
                            var o = await Run(g => new WorkerRequest(model.Path, todo.Select(k => files[k]).ToList(), output, g, lang, settings.WhisperTranslates, choice.Threads, vad), null);
                            if (!o.Ok) return (o, null, null);
                            last = o;
                            for (var j = 0; j < todo.Count; j++)
                            {
                                var k = todo[j];
                                candidates[k].Add(new LanguagePick.Candidate(lang,
                                    j < o.Result!.Tracks.Count ? o.Result.Tracks[j] : new List<WorkerSegment>(), windows[k].Seconds));
                            }
                            if (lang == order[0]) todo = todo.Where(k => !LanguagePick.Sure(candidates[k][0])).ToList();
                        }
                        Log.Info($"session {manifest.Id}: part {i + 1}: {windows.Count} window(s) in {order[0]}, " +
                                 $"{candidates.Count(c => c.Count > 1)} decoded again in {string.Join("+", order.Skip(1))}");
                        for (var k = 0; k < windows.Count; k++)
                        {
                            var pick = LanguagePick.Best(candidates[k]);
                            cp.Picked[$"{key}:{k}"] = pick.Language;
                            segs.AddRange(Shift(pick.Kept, p.Start + windows[k].Start));
                        }
                    }
                    if (last?.Result is { } lr)
                    {
                        cp.Runtime = lr.Runtime;
                        cp.Device = lr.Device;
                    }
                    cp.Done[key] = segs;
                    cp.Save(dir);
                    fraction?.Report((double)++doneParts / plan.Count);
                    // the part is in the checkpoint: its cut audio is not needed again (a 72 min mixed run kept ~150 MB)
                    var stem = $"part-{p.Track}-{p.Index}";
                    foreach (var f in temp.Where(t => Path.GetFileName(t) is var n && (n == stem + ".whisper-tmp.wav" || n.StartsWith(stem + "-"))).ToList())
                    {
                        try { File.Delete(f); temp.Remove(f); }
                        catch (IOException) { }
                        catch (UnauthorizedAccessException) { }
                    }
                }
                if (set is not null)
                    Log.Info($"session {manifest.Id}: mixed {spec}: {cp.Picked.Count} window(s), kept " +
                             string.Join(", ", cp.Picked.Values.GroupBy(v => v).Select(g => $"{g.Key} {g.Count()}")));
                var tracks = Enumerable.Range(0, inputs.Count)
                    .Select(t => plan.Where(p => p.Track == t).OrderBy(p => p.Index)
                        .SelectMany(p => cp.Done.TryGetValue(TranscriptCheckpoint.Key(p.Track, p.Index), out var s) ? s : new List<WorkerSegment>())
                        .ToList())
                    .ToList();
                var merged = new WorkerResult
                {
                    Ok = true,
                    Runtime = last?.Result?.Runtime ?? cp.Runtime,
                    Device = last?.Result?.Device ?? cp.Device,
                    Language = set is not null ? spec : cp.Detected ?? last?.Result?.Language,
                    Tracks = tracks,
                };
                return (null, last, merged);
            }

            var parts = TranscriptParts.Plan(inputs.Select(TranscriptParts.Seconds).ToList(), spec, partLength);
            WorkerOutcome? failed = null, lastRun = null;
            WorkerResult? decoded = null;
            if (parts is null)
            {
                var o = await Run(Request, trackProgress);
                if (o.Ok)
                {
                    lastRun = o;
                    decoded = o.Result!;
                }
                else failed = o;
            }
            else (failed, lastRun, decoded) = await RunPartsAsync(parts);

            if (failed is not null)
            {
                var interrupted = failed.Interrupted;
                info.Status = interrupted ? "interrupted" : "failed";
                info.ExitCode = failed.ExitCode;
                info.Runtime = failed.Result?.Runtime;
                info.Error = interrupted ? Loc.T("txe_interrupted") : failed.Reason;
                Log.Warn($"session {manifest.Id}: transcription {(interrupted ? "interrupted, resumes at the next start" : "failed")}: {failed.Reason}");
            }
            else
            {
                var result = decoded!;
                info.Runtime = result.Runtime;
                info.Device = result.Device;
                info.ExitCode = lastRun?.ExitCode ?? 0;
                if (result.Language is { Length: > 0 } decodedIn) info.Language = decodedIn;
                lines.AddRange(Clean(result.Tracks, speakers, info.Language ?? spec, out var dropped));
                Log.Info($"session {manifest.Id}: filters: {lines.Count} line(s) kept, {dropped} dropped (noise, low confidence, other script, repeats), " +
                         $"{lines.Count(l => l.Echo)} mic line(s) tagged echo");
                info.Files = WriteTranscriptFiles(dir, manifest, info, lines);
                info.Status = "done";
                TranscriptCheckpoint.Delete(dir);
                info.Seconds = Math.Round(sw.Elapsed.TotalSeconds, 1);
                Log.Info($"session {manifest.Id}: transcription end, {model.Key} on {info.Runtime}: {lines.Count} lines in {info.Seconds} s");
            }
        }
        catch (OperationCanceledException)
        {
            info.Status = "failed";
            info.Error = Loc.T("txe_cancelled");
        }
        catch (Exception ex)
        {
            Log.Error("transcription failed", ex);
            var ending = WorkerStop.Ending;
            info.Status = ending ? "interrupted" : "failed";
            info.Error = ending ? Loc.T("txe_interrupted") : Loc.F("txe_failed", ex.Message);
        }
        finally
        {
            foreach (var t in temp)
            {
                try
                {
                    File.Delete(t);
                    Log.Info($"removed temporary transcription input {t}");
                }
                catch (Exception ex)
                {
                    Log.Error($"could not remove {t}", ex);
                }
            }
        }

        if (info.Status == "done")
        {
            // the 16 kHz copies were only this transcript's input (Keep speech copies off): they go now, after
            // session.json stops naming them, so a crash in between never leaves it pointing at a copy that is gone
            var copies = SessionFinalizer.DetachTemporarySpeechCopies(manifest);
            manifest.Files.RemoveAll(f => f.Name.StartsWith("transcript.", StringComparison.Ordinal));
            manifest.Files.Add(new FileEntry { Name = "transcript.md", Description = "text of both tracks with time and speaker (You / Others)" });
            manifest.Files.Add(new FileEntry { Name = "transcript.srt", Description = "same transcript as subtitles" });
            // a copy goes only once a session.json that no longer names it is on disk: when that write fails they stay
            // listed (the session.json on disk still names them, and they are there)
            if (!TrySave(dir, manifest, info)) SessionFinalizer.ReattachSpeechCopies(manifest, copies);
            else if (SessionFinalizer.DeleteDetachedSpeechCopies(dir, manifest, copies)) Save(dir, manifest, info);
            return info;
        }
        return Save(dir, manifest, info);
    }

    /// <summary>
    /// Called when RecBox closes or restarts: a transcript still "pending" in session.json becomes
    /// "interrupted" with the reason, so the folder never claims a transcript is on its way. So does one that was queued and
    /// has not written its result, whatever an earlier run left there (off, failed, model-missing, done: Transcribe again).
    /// </summary>
    public static bool MarkInterrupted(string dir, string reason) => MarkPending(dir, "interrupted", reason);

    /// <summary>
    /// The recordings under <paramref name="root"/> whose transcript was interrupted (RecBox closed or Windows ended while it
    /// ran): at start they are queued again and resume from their checkpoint (<see cref="TranscriptCheckpoint"/>). 1.3.8 and
    /// before wrote "failed" for a worker that Windows ended: those have its exit code and are resumed too.
    /// </summary>
    public static List<string> InterruptedSessions(string root)
    {
        var list = new List<string>();
        try
        {
            if (!Directory.Exists(root)) return list;
            foreach (var d in Directory.EnumerateDirectories(root))
                if (File.Exists(Path.Combine(d, "session.json")) && !SessionFinalizer.IsBeingSaved(d)
                    && SessionManifest.Load(d)?.Transcript is { } t && ResumesAtStart(t))
                    list.Add(d);
        }
        catch (Exception ex)
        {
            Log.Warn($"interrupted transcripts not looked for in {root}: {ex.Message}");
        }
        return list;
    }

    /// <summary>A transcript job that threw before it wrote its own status: "pending" becomes "failed".</summary>
    public static bool MarkFailed(string dir, string reason) => MarkPending(dir, "failed", reason);

    /// <summary>Transcripts queued or running in this process, by folder, with the language once known; gone when the result is written.</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string?> Unfinished = new(StringComparer.OrdinalIgnoreCase);

    internal static void Queued(string dir) => Unfinished[Path.GetFullPath(dir)] = null;

    private static bool ResumesAtStart(TranscriptInfo t) =>
        t.Status == "interrupted" || (t.Status == "failed" && WorkerStop.FromOutside(t.ExitCode));

    private static bool MarkPending(string dir, string status, string reason)
    {
        // read-check-write under the same lock as the transcript's own save, so a transcript that
        // finishes at the same moment is never overwritten
        lock (ManifestWriteGate)
        {
            var m = SessionManifest.Load(dir);
            if (m is null) return false;
            string? language = null;
            var queued = status == "interrupted" && Unfinished.TryGetValue(Path.GetFullPath(dir), out language);
            if (m.Transcript.Status != "pending")
            {
                if (!queued) return false;
                if (!ResumesAtStart(m.Transcript)) m.Transcript = new TranscriptInfo(); // an older run's result
            }
            m.Transcript.Language = language ?? m.Transcript.Language; // its checkpoint fits only this language
            m.Transcript.Status = status;
            m.Transcript.Error = reason;
            try
            {
                m.Save(dir);
                Log.Info($"session {m.Id}: transcript marked {status} ({reason})");
                return true;
            }
            catch (Exception ex)
            {
                Log.Error("could not update session.json", ex);
                return false;
            }
        }
    }

    /// <summary>Serializes the transcript's writes to session.json (they share session.json.tmp).</summary>
    private static readonly object ManifestWriteGate = new();

    /// <summary>Saves session.json under the same lock as the transcript's writes (the live transcript uses it).</summary>
    public static bool SaveManifest(string dir, SessionManifest manifest)
    {
        lock (ManifestWriteGate)
        {
            try
            {
                manifest.Save(dir);
                return true;
            }
            catch (Exception ex)
            {
                Log.Error("could not update session.json", ex);
                return false;
            }
        }
    }

    private static TranscriptInfo Save(string dir, SessionManifest manifest, TranscriptInfo info)
    {
        TrySave(dir, manifest, info);
        return info;
    }

    /// <summary>False when session.json could not be written: the one on disk is the last one written.</summary>
    private static bool TrySave(string dir, SessionManifest manifest, TranscriptInfo info)
    {
        manifest.Transcript = info;
        lock (ManifestWriteGate)
        {
            try
            {
                manifest.Save(dir);
                Unfinished.TryRemove(Path.GetFullPath(dir), out _);
                return true;
            }
            catch (Exception ex)
            {
                Log.Error("could not update session.json", ex);
                return false;
            }
        }
    }

    /// <summary>Whisper's markers for non-speech and its stock phrases, not words anyone said.</summary>
    internal static bool IsNoise(string text) => TranscriptFilter.IsNoise(text);

    /// <summary>
    /// The worker's segments to transcript lines, through the same filters as live text: tags and stock phrases out,
    /// low confidence dropped or marked "[?]", other scripts out, loops collapsed within a line and across lines,
    /// and mic lines that are the speakers heard by the mic tagged echo (kept).
    /// </summary>
    public static List<TranscriptLine> Clean(IReadOnlyList<List<WorkerSegment>> tracks, IReadOnlyList<string> speakers, string language, out int dropped)
    {
        var lines = new List<TranscriptLine>();
        var quiet = new HashSet<TranscriptLine>(ReferenceEqualityComparer.Instance);
        var total = 0;
        for (var t = 0; t < tracks.Count && t < speakers.Count; t++)
        {
            foreach (var seg in tracks[t])
            {
                total++;
                var allowed = Languages.Allowed(language, language);
                if (TranscriptFilter.Filter(seg, allowed) is not { } piece) continue;
                var text = TranscriptFilter.Join(new[] { piece });
                if (TranscriptFilter.IsNoise(text.Replace("[?]", "").Trim())) continue;
                var line = new TranscriptLine(TimeSpan.FromSeconds(seg.Start), TimeSpan.FromSeconds(Math.Max(seg.Start, seg.End)), speakers[t], text);
                lines.Add(line);
                if (seg.NoSpeech >= TranscriptFilter.QuietNoSpeech) quiet.Add(line);
            }
        }
        lines.Sort((a, b) => a.Start.CompareTo(b.Start));
        lines = TranscriptFilter.CollapseLineRuns(lines, l => l.Text, l => l.Speaker);
        // the live text's repeat rule, with quiet audio marked: a line said again over quiet audio within 120 s is a filler loop
        lines = TranscriptFilter.DropRepeats(lines, l => l.Text, l => l.Speaker, l => l.Start.TotalSeconds, l => quiet.Contains(l));
        var remote = lines.Where(l => l.Speaker != "You").Select(l => new TimedText(l.Start.TotalSeconds, l.End.TotalSeconds, l.Text)).ToList();
        lines = lines.Select(l => l.Speaker == "You" && EchoTag.Check(new TimedText(l.Start.TotalSeconds, l.End.TotalSeconds, l.Text), remote)
            ? l with { Echo = true } : l).ToList();
        dropped = total - lines.Count;
        return lines;
    }

    /// <summary>Length of the longest track in seconds, 0 when no track can be read.</summary>
    internal static double AudioSeconds(string dir, SessionManifest manifest)
    {
        double max = 0;
        foreach (var t in manifest.Sources)
            foreach (var f in new[] { t.SpeechFile, t.File })
            {
                if (string.IsNullOrEmpty(f)) continue;
                var p = Path.Combine(dir, f);
                if (!File.Exists(p)) continue;
                try
                {
                    max = Math.Max(max, Audio.AudioFiles.Seconds(p));
                    break;
                }
                catch
                {
                    // not a readable WAV or Opus file: try the next file
                }
            }
        // no track readable: the length session.json recorded (0 only when that is missing too)
        return max > 0 ? max : Math.Max(0, manifest.DurationSeconds);
    }

    private static string Stamp(TimeSpan t) => t.ToString(t.TotalHours >= 1 ? @"h\:mm\:ss" : @"mm\:ss", CultureInfo.InvariantCulture);

    /// <summary>
    /// Writes transcript.md and transcript.srt. The brief's names in session.json ("speakers") label the tracks and fix
    /// the name spellings; the lines themselves keep You / Others (the echo check reads them).
    /// </summary>
    internal static List<string> WriteTranscriptFiles(string dir, SessionManifest manifest, TranscriptInfo info, List<TranscriptLine> lines)
    {
        var names = manifest.Speakers;
        var shown = names is null ? lines : lines.Select(l => l with { Speaker = names.Label(l.Speaker), Text = names.Fix(l.Text) }).ToList();
        WriteMarkdown(Path.Combine(dir, "transcript.md"), manifest, info, shown);
        WriteSrt(Path.Combine(dir, "transcript.srt"), shown);
        return new List<string> { "transcript.md", "transcript.srt" };
    }

    private static void WriteMarkdown(string path, SessionManifest m, TranscriptInfo info, List<TranscriptLine> lines)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# Recording {m.Id}");
        sb.AppendLine();
        sb.AppendLine($"- Started: {m.StartedLocal:yyyy-MM-dd HH:mm:ss zzz}");
        sb.AppendLine($"- Length: {TimeSpan.FromSeconds(m.DurationSeconds):hh\\:mm\\:ss}");
        sb.AppendLine($"- Speakers: {Coaching.SpeakerNames.LegendOf(m.Speakers)}");
        sb.AppendLine($"- Whisper model: {info.Model}{(info.Device is { } d ? $" on {d}" : "")}, mode: {info.Mode}, language: {Languages.Name(info.Language)}" +
                      $"{(Languages.IsAuto(info.LanguageSetting) && !Languages.IsAuto(info.Language) ? " (detected)" : "")}");
        sb.AppendLine($"- [?] marks words the model was unsure of; \"{m.Speakers?.Label("You") ?? "You"} (echo?)\" is the microphone hearing the speakers");
        sb.AppendLine();
        foreach (var l in lines) sb.AppendLine($"[{Stamp(l.Start)}] **{l.Speaker}{(l.Echo ? " (echo?)" : "")}:** {l.Text}");
        File.WriteAllText(path, sb.ToString());
    }

    private static void WriteSrt(string path, List<TranscriptLine> lines)
    {
        var sb = new StringBuilder();
        var i = 1;
        foreach (var l in lines)
        {
            sb.AppendLine((i++).ToString(CultureInfo.InvariantCulture));
            sb.AppendLine($"{l.Start:hh\\:mm\\:ss\\,fff} --> {l.End:hh\\:mm\\:ss\\,fff}");
            sb.AppendLine($"{l.Speaker}: {l.Text}");
            sb.AppendLine();
        }
        File.WriteAllText(path, sb.ToString());
    }
}
