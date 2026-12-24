using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using KspMissionControl.Companion.Setup;
using KspMissionControl.Contracts;
using OpenVinoSharp;

namespace KspMissionControl.Companion.Inference;

public sealed record NpuLlmOptions(
    string ModelDir,
    string CacheDir,
    string PreferredDevice = "NPU",
    int MaxPromptLen = 512,
    int MinResponseLen = 96,
    int MaxNewTokens = 96,
    float Temperature = 0.65f,
    float TopP = 0.85f,
    int TopK = 20,
    float RepetitionPenalty = 1.1f,
    bool AllowCpuFallbackOnMissingNpu = false);

public sealed record LlmChatterResult(
    string TextDe,
    string TextEn,
    string SpanishText,
    bool UsedFallback,
    string RawOutput,
    string DeviceUsed,
    bool CacheHit);

public interface ILlmTextGenerator
{
    bool IsReady { get; }
    string ActiveDevice { get; }
    string DeviceFullName { get; }
    string ModelName { get; }
    bool CacheHit { get; }
    long LoadTimeMs { get; }
    string? InitError { get; }

    Task<LlmChatterResult> GenerateChatterAsync(
        FlightEventType eventType,
        TelemetrySnapshot telemetry,
        SpeakerRole speakerRole,
        string speakerName,
        string? details,
        DisplayLanguage activeLanguage,
        CancellationToken ct = default);
}

public sealed class NpuLlmEngine : ILlmTextGenerator, IDisposable
{
    private static readonly string[] RequiredModelFiles =
    [
        "openvino_model.xml",
        "openvino_model.bin",
        "openvino_tokenizer.xml",
        "openvino_tokenizer.bin",
        "openvino_detokenizer.xml",
        "openvino_detokenizer.bin"
    ];

    private readonly NpuLlmOptions _options;
    private readonly Action<string> _log;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _lifecycleLock = new();
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly ManualResetEventSlim _opsDrained = new(true);

    private IntPtr _pipeline;
    private IntPtr _genConfig;
    private int _activeOps;
    private long _generationCounter;
    private long _idleVariationCounter;
    private string? _lastIdleEn;
    private string? _lastIdleDe;
    private bool _initAttempted;
    private bool _disposed;

    public NpuLlmEngine(NpuLlmOptions options, Action<string>? log = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _log = log ?? (_ => { });
        ModelName = string.IsNullOrWhiteSpace(options.ModelDir)
            ? "Qwen2.5-1.5B-Instruct-int4-ov"
            : Path.GetFileName(options.ModelDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (string.IsNullOrWhiteSpace(ModelName))
        {
            ModelName = "Qwen2.5-1.5B-Instruct-int4-ov";
        }
    }

    public bool IsReady { get; private set; }
    public string ActiveDevice { get; private set; } = string.Empty;
    public string DeviceFullName { get; private set; } = string.Empty;
    public string ModelName { get; }
    public bool CacheHit { get; private set; }
    public long LoadTimeMs { get; private set; }
    public string? InitError { get; private set; }
    public IReadOnlyList<string> AvailableDevices { get; private set; } = Array.Empty<string>();

    public bool Initialize()
    {
        CancellationToken disposeToken = EnterOperation(CancellationToken.None, out CancellationTokenSource? linkedCts);
        bool acquired = false;
        try
        {
            _gate.Wait(disposeToken);
            acquired = true;
            if (_disposed)
            {
                throw new ObjectDisposedException(GetType().FullName);
            }

            return InitializeCoreLocked();
        }
        finally
        {
            if (acquired)
            {
                _gate.Release();
            }
            ExitOperation(linkedCts);
        }
    }

    public async Task<bool> InitializeAsync(CancellationToken ct = default)
    {
        CancellationToken effectiveCt = EnterOperation(ct, out CancellationTokenSource? linkedCts);
        bool acquired = false;
        try
        {
            await _gate.WaitAsync(effectiveCt).ConfigureAwait(false);
            acquired = true;
            if (_disposed)
            {
                throw new ObjectDisposedException(GetType().FullName);
            }

            return await Task.Run(InitializeCoreLocked, effectiveCt).ConfigureAwait(false);
        }
        finally
        {
            if (acquired)
            {
                _gate.Release();
            }
            ExitOperation(linkedCts);
        }
    }

    public async Task<LlmChatterResult> GenerateChatterAsync(
        FlightEventType eventType,
        TelemetrySnapshot telemetry,
        SpeakerRole speakerRole,
        string speakerName,
        string? details,
        DisplayLanguage activeLanguage,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(telemetry);

        CancellationToken effectiveCt = EnterOperation(ct, out CancellationTokenSource? linkedCts);
        bool acquired = false;
        try
        {
            await _gate.WaitAsync(effectiveCt).ConfigureAwait(false);
            acquired = true;

            if (_disposed)
            {
                throw new ObjectDisposedException(GetType().FullName);
            }

            if (!_initAttempted)
            {
                InitializeCoreLocked();
            }

            if (!IsReady || _pipeline == IntPtr.Zero)
            {
                LlmChatterResult fallback = LlmFallbackTemplates.Generate(
                    eventType,
                    telemetry,
                    speakerRole,
                    speakerName,
                    details,
                    rawOutput: InitError ?? "LLM uninitialized",
                    deviceUsed: string.IsNullOrEmpty(ActiveDevice) ? "Fallback" : ActiveDevice,
                    cacheHit: false);
                return fallback;
            }

            long variationIndex = eventType == FlightEventType.IdleChatter
                ? Interlocked.Increment(ref _idleVariationCounter) - 1
                : 0;
            string? avoidHint = eventType == FlightEventType.IdleChatter ? (_lastIdleEn ?? _lastIdleDe) : null;

            string prompt = BuildPrompt(eventType, telemetry, speakerRole, speakerName, details, variationIndex, avoidHint);
            string rawOutput = await Task.Run(() => RunGenerateLocked(prompt), effectiveCt).ConfigureAwait(false);

            LlmChatterResult parsed = LlmResponseParser.Parse(
                rawOutput,
                activeLanguage,
                eventType,
                telemetry,
                speakerRole,
                speakerName,
                details,
                ActiveDevice,
                CacheHit);

            if (eventType == FlightEventType.IdleChatter && !string.IsNullOrWhiteSpace(parsed.TextEn))
            {
                _lastIdleEn = parsed.TextEn;
                _lastIdleDe = parsed.TextDe;
            }

            return parsed;
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not ObjectDisposedException)
        {
            _log($"[LLM] Inference error on '{ActiveDevice}', using template fallback: {ex.Message}");
            return LlmFallbackTemplates.Generate(
                eventType,
                telemetry,
                speakerRole,
                speakerName,
                details,
                rawOutput: ex.Message,
                deviceUsed: ActiveDevice,
                cacheHit: CacheHit);
        }
        finally
        {
            if (acquired)
            {
                _gate.Release();
            }
            ExitOperation(linkedCts);
        }
    }

    private CancellationToken EnterOperation(CancellationToken ct, out CancellationTokenSource? linkedCts)
    {
        lock (_lifecycleLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _activeOps++;
            _opsDrained.Reset();
            if (ct.CanBeCanceled)
            {
                linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token);
                return linkedCts.Token;
            }

            linkedCts = null;
            return _disposeCts.Token;
        }
    }

    private void ExitOperation(CancellationTokenSource? linkedCts)
    {
        linkedCts?.Dispose();
        lock (_lifecycleLock)
        {
            _activeOps--;
            if (_activeOps == 0)
            {
                _opsDrained.Set();
            }
        }
    }

    private static readonly string[] IdleTopicHints =
    [
        "Cabin environmental control, pressure, and thermal loop status",
        "Star tracker alignment, orbital horizon view, and attitude hold",
        "Propellant balance, RCS thruster readiness, and reaction wheels",
        "Life support oxygen levels, cabin comfort, and crew snack check",
        "Ground tracking station handover and CommNet antenna alignment",
        "Instrument panel sweep, battery charge, and solar array output",
        "Orbital mechanics check, apoapsis/periapsis drift, and navigation",
        "Routine mission timeline review and payload bay telemetry check"
    ];

    public static string BuildPrompt(
        FlightEventType eventType,
        TelemetrySnapshot telemetry,
        SpeakerRole speakerRole,
        string speakerName,
        string? details)
    {
        return BuildPrompt(eventType, telemetry, speakerRole, speakerName, details, variationIndex: 0, recentUtteranceHint: null);
    }

    public static string BuildPrompt(
        FlightEventType eventType,
        TelemetrySnapshot telemetry,
        SpeakerRole speakerRole,
        string speakerName,
        string? details,
        long variationIndex,
        string? recentUtteranceHint = null)
    {
        ArgumentNullException.ThrowIfNull(telemetry);

        string vessel = string.IsNullOrWhiteSpace(telemetry.VesselName) ? "Kerbal-1" : telemetry.VesselName.Trim();
        string body = string.IsNullOrWhiteSpace(telemetry.BodyName) ? "Kerbin" : telemetry.BodyName.Trim();
        string situation = string.IsNullOrWhiteSpace(telemetry.Situation) ? "FLIGHT" : telemetry.Situation.Trim();
        string crewSummary = telemetry.IsManned
            ? (telemetry.CrewNames is { Count: > 0 } ? $"Manned ({string.Join(", ", telemetry.CrewNames.Take(3))})" : "Manned")
            : "Unmanned probe";
        string speaker = string.IsNullOrWhiteSpace(speakerName) ? speakerRole.ToString() : speakerName.Trim();
        string extra = string.IsNullOrWhiteSpace(details) ? eventType.ToString() : details.Trim();

        const string systemPrompt =
            "You are a Kerbal Space Program Apollo-era radio chatter writer. " +
            "DE MUST be written in German (Deutsch), EN in English, and ES in Spanish. " +
            "Output ONLY 3 labeled lines with no markdown, no quotes, and no extra text:\n" +
            "DE: <short German radio callout, 6 to 14 words>\n" +
            "EN: <short English radio callout, 6 to 14 words>\n" +
            "ES: <short natural spoken Spanish radio sentence, 8 to 14 words, no abbreviations>\n" +
            "Example:\n" +
            "DE: Booster bestätigt Stufentrennung, zweite Stufe zündet planmäßig.\n" +
            "EN: Booster confirms stage separation, second stage ignition is nominal.\n" +
            "ES: Control confirma separación de etapa, encendido de segunda fase completamente nominal.";

        string idleGuidance = string.Empty;
        if (eventType == FlightEventType.IdleChatter)
        {
            long safeIdx = variationIndex == long.MinValue ? 0 : Math.Abs(variationIndex);
            string topic = IdleTopicHints[(int)(safeIdx % IdleTopicHints.Length)];
            idleGuidance = $"\nTopic Focus #{safeIdx + 1}: {topic}.";
            if (!string.IsNullOrWhiteSpace(recentUtteranceHint))
            {
                string trimmedHint = recentUtteranceHint.Trim();
                if (trimmedHint.Length > 72)
                {
                    trimmedHint = trimmedHint[..72];
                }
                idleGuidance += $"\nUse fresh wording and avoid repeating: \"{trimmedHint}\"";
            }
        }

        if (eventType == FlightEventType.Crash)
        {
            idleGuidance += telemetry.IsManned
                ? $"\nIncident Context: Non-fatal anomaly ({extra}). Crew SURVIVED inside cockpit — report impact or structural damage urgently while confirming crew is safe."
                : $"\nIncident Context: Critical vehicle anomaly ({extra}). Report emergency telemetry alert from Mission Control.";
        }

        string userPrompt = string.Create(
            CultureInfo.InvariantCulture,
            $"Event: {eventType} ({extra})\n" +
            $"Speaker: {speaker} ({speakerRole})\n" +
            $"Vessel: {vessel} [{crewSummary}], Body: {body}, Situation: {situation}\n" +
            $"Telemetry: Alt={telemetry.AltitudeM:F0}m, Speed={telemetry.SpeedMps:F1}m/s, " +
            $"G={telemetry.GeeForce:F2}, Q={telemetry.DynamicPressureKpa:F1}kPa, " +
            $"Fuel={Math.Clamp(telemetry.FuelFraction, 0.0, 1.0) * 100.0:F0}%, CommNet={telemetry.CommNetState}{idleGuidance}");

        return $"<|im_start|>system\n{systemPrompt}<|im_end|>\n<|im_start|>user\n{userPrompt}<|im_end|>\n<|im_start|>assistant\n";
    }

    private bool InitializeCoreLocked()
    {
        _initAttempted = true;
        FreeNativeHandlesLocked();
        IsReady = false;
        CacheHit = false;
        LoadTimeMs = 0;

        string modelDir = string.IsNullOrWhiteSpace(_options.ModelDir)
            ? string.Empty
            : Path.GetFullPath(_options.ModelDir);
        string cacheDir = string.IsNullOrWhiteSpace(_options.CacheDir)
            ? Path.GetFullPath(Path.Combine(Path.GetTempPath(), "kmc_ov_cache"))
            : Path.GetFullPath(_options.CacheDir);

        if (string.IsNullOrEmpty(modelDir) || !Directory.Exists(modelDir))
        {
            InitError = $"LLM model directory not found at '{modelDir}'. Run --setup first.";
            _log($"[LLM] {InitError}");
            return false;
        }

        foreach (string req in RequiredModelFiles)
        {
            string full = Path.Combine(modelDir, req);
            if (!File.Exists(full) || new FileInfo(full).Length <= 0)
            {
                InitError = $"Missing or empty LLM model file '{full}'. Run --setup first.";
                _log($"[LLM] {InitError}");
                return false;
            }
        }

        try
        {
            using var core = new Core();
            IReadOnlyList<string> devices = core.GetAvailableDevices();
            AvailableDevices = devices.ToArray();

            string preferred = string.IsNullOrWhiteSpace(_options.PreferredDevice) ? "NPU" : _options.PreferredDevice.Trim();
            bool hasPreferred = devices.Any(d => string.Equals(d, preferred, StringComparison.OrdinalIgnoreCase));

            string selectedDevice;
            if (hasPreferred)
            {
                selectedDevice = devices.First(d => string.Equals(d, preferred, StringComparison.OrdinalIgnoreCase));
            }
            else if (_options.AllowCpuFallbackOnMissingNpu &&
                     devices.Any(d => string.Equals(d, "CPU", StringComparison.OrdinalIgnoreCase)))
            {
                selectedDevice = "CPU";
                _log($"[LLM] Preferred device '{preferred}' unavailable (Available: [{string.Join(", ", devices)}]); falling back to CPU.");
            }
            else
            {
                InitError = $"Required OpenVINO device '{preferred}' not found. AvailableDevices=[{string.Join(", ", devices)}].";
                _log($"[LLM] {InitError}");
                return false;
            }

            ActiveDevice = selectedDevice;
            try
            {
                DeviceFullName = core.GetProperty(selectedDevice, "FULL_DEVICE_NAME");
            }
            catch
            {
                DeviceFullName = selectedDevice;
            }

            _log($"[LLM] OpenVINO AvailableDevices=[{string.Join(", ", devices)}], SelectedDevice={ActiveDevice}, FULL_DEVICE_NAME={DeviceFullName}");

            Directory.CreateDirectory(cacheDir);
            (int preBlobCount, DateTime preMaxWriteUtc) = SnapshotCacheBlobs(cacheDir);

            string nativeModelDir = ModelPaths.ToNativePath(modelDir, maxSafeLength: 200);
            string nativeCacheDir = ModelPaths.ToNativePath(cacheDir, maxSafeLength: 180);

            var sw = Stopwatch.StartNew();
            int status = OpenVinoGenAiNative.ov_genai_llm_pipeline_create(
                nativeModelDir,
                ActiveDevice,
                (UIntPtr)6,
                out _pipeline,
                "MAX_PROMPT_LEN",
                _options.MaxPromptLen.ToString(CultureInfo.InvariantCulture),
                "MIN_RESPONSE_LEN",
                _options.MinResponseLen.ToString(CultureInfo.InvariantCulture),
                "CACHE_DIR",
                nativeCacheDir);

            if ((status != 0 || _pipeline == IntPtr.Zero) && preBlobCount > 0)
            {
                _log($"[LLM] Pipeline load returned status {status} with existing cache blobs; clearing '{cacheDir}' and retrying cold compile.");
                ClearCacheBlobs(cacheDir);
                preBlobCount = 0;
                preMaxWriteUtc = DateTime.MinValue;
                sw.Restart();
                status = OpenVinoGenAiNative.ov_genai_llm_pipeline_create(
                    nativeModelDir,
                    ActiveDevice,
                    (UIntPtr)6,
                    out _pipeline,
                    "MAX_PROMPT_LEN",
                    _options.MaxPromptLen.ToString(CultureInfo.InvariantCulture),
                    "MIN_RESPONSE_LEN",
                    _options.MinResponseLen.ToString(CultureInfo.InvariantCulture),
                    "CACHE_DIR",
                    nativeCacheDir);
            }

            sw.Stop();
            LoadTimeMs = sw.ElapsedMilliseconds;

            if (status != 0 || _pipeline == IntPtr.Zero)
            {
                InitError = $"ov_genai_llm_pipeline_create failed on '{ActiveDevice}' with status {status}.";
                _log($"[LLM] {InitError}");
                FreeNativeHandlesLocked();
                return false;
            }

            (int postBlobCount, DateTime postMaxWriteUtc) = SnapshotCacheBlobs(cacheDir);
            bool cacheReused = preBlobCount > 0 && postBlobCount > 0 && postMaxWriteUtc <= preMaxWriteUtc.AddSeconds(1);
            CacheHit = cacheReused;

            int cfgStatus = OpenVinoGenAiNative.ov_genai_generation_config_create(out _genConfig);
            if (cfgStatus != 0 || _genConfig == IntPtr.Zero)
            {
                InitError = $"ov_genai_generation_config_create failed with status {cfgStatus}.";
                _log($"[LLM] {InitError}");
                FreeNativeHandlesLocked();
                return false;
            }

            _ = OpenVinoGenAiNative.ov_genai_generation_config_set_max_new_tokens(_genConfig, (UIntPtr)_options.MaxNewTokens);
            _ = OpenVinoGenAiNative.ov_genai_generation_config_set_min_new_tokens(_genConfig, (UIntPtr)16);
            _ = OpenVinoGenAiNative.ov_genai_generation_config_set_do_sample(_genConfig, true);
            _ = OpenVinoGenAiNative.ov_genai_generation_config_set_temperature(_genConfig, _options.Temperature);
            _ = OpenVinoGenAiNative.ov_genai_generation_config_set_top_k(_genConfig, (UIntPtr)Math.Max(1, _options.TopK));
            _ = OpenVinoGenAiNative.ov_genai_generation_config_set_top_p(_genConfig, _options.TopP);
            _ = OpenVinoGenAiNative.ov_genai_generation_config_set_repetition_penalty(_genConfig, _options.RepetitionPenalty);
            _ = OpenVinoGenAiNative.ov_genai_generation_config_set_eos_token_id(_genConfig, 151645L);
            _ = OpenVinoGenAiNative.ov_genai_generation_config_validate(_genConfig);

            IsReady = true;
            InitError = null;
            _log($"[LLM] Loaded '{ModelName}' on EXECUTION_DEVICES={ActiveDevice} ({DeviceFullName}) in {LoadTimeMs} ms | LlmCacheHit={CacheHit} (PreBlobs={preBlobCount}, PostBlobs={postBlobCount}, CacheDir='{cacheDir}')");
            return true;
        }
        catch (Exception ex)
        {
            InitError = $"Failed to initialize OpenVINO GenAI LLM on '{_options.PreferredDevice}': {ex.Message}";
            _log($"[LLM] {InitError}");
            FreeNativeHandlesLocked();
            return false;
        }
    }

    private string RunGenerateLocked(string prompt)
    {
        IntPtr results = IntPtr.Zero;
        IntPtr metrics = IntPtr.Zero;
        try
        {
            ulong seq = (ulong)Interlocked.Increment(ref _generationCounter);
            ulong rotatedSeed = MixSeed64(unchecked((ulong)Environment.TickCount64) ^ (seq * 0x9E3779B97F4A7C15UL));
            if (rotatedSeed == 0UL)
            {
                rotatedSeed = 1UL;
            }
            _ = OpenVinoGenAiNative.ov_genai_generation_config_set_rng_seed(_genConfig, (UIntPtr)rotatedSeed);

            int status = OpenVinoGenAiNative.ov_genai_llm_pipeline_generate(
                _pipeline,
                prompt,
                _genConfig,
                IntPtr.Zero,
                out results);

            if (status != 0 || results == IntPtr.Zero)
            {
                throw new InvalidOperationException($"ov_genai_llm_pipeline_generate failed with status {status}.");
            }

            UIntPtr bufSize = UIntPtr.Zero;
            int sizeStatus = OpenVinoGenAiNative.ov_genai_decoded_results_get_string(results, null, ref bufSize);
            if (sizeStatus != 0 || (ulong)bufSize == 0)
            {
                throw new InvalidOperationException($"ov_genai_decoded_results_get_string size query failed (status={sizeStatus}, size={(ulong)bufSize}).");
            }

            int byteLen = checked((int)(ulong)bufSize);
            byte[] buf = new byte[byteLen];
            int strStatus = OpenVinoGenAiNative.ov_genai_decoded_results_get_string(results, buf, ref bufSize);
            if (strStatus != 0)
            {
                throw new InvalidOperationException($"ov_genai_decoded_results_get_string failed with status {strStatus}.");
            }

            int validLen = Array.IndexOf(buf, (byte)0);
            if (validLen < 0)
            {
                validLen = buf.Length;
            }
            string decoded = Encoding.UTF8.GetString(buf, 0, validLen);

            if (OpenVinoGenAiNative.ov_genai_decoded_results_get_perf_metrics(results, out metrics) == 0 &&
                metrics != IntPtr.Zero)
            {
                _ = OpenVinoGenAiNative.ov_genai_perf_metrics_get_load_time(metrics, out float loadMs);
                _ = OpenVinoGenAiNative.ov_genai_perf_metrics_get_ttft(metrics, out float ttftMs, out _);
                _ = OpenVinoGenAiNative.ov_genai_perf_metrics_get_tpot(metrics, out float tpotMs, out _);
                _ = OpenVinoGenAiNative.ov_genai_perf_metrics_get_throughput(metrics, out float tokPerSec, out _);
                _ = OpenVinoGenAiNative.ov_genai_perf_metrics_get_num_input_tokens(metrics, out UIntPtr inTok);
                _ = OpenVinoGenAiNative.ov_genai_perf_metrics_get_num_generation_tokens(metrics, out UIntPtr outTok);

                _log($"[LLM] PerfMetrics device={ActiveDevice} load={loadMs:F1}ms inTok={(ulong)inTok} outTok={(ulong)outTok} TTFT={ttftMs:F1}ms TPOT={tpotMs:F1}ms throughput={tokPerSec:F1}tok/s");
            }

            return decoded;
        }
        finally
        {
            if (metrics != IntPtr.Zero)
            {
                OpenVinoGenAiNative.ov_genai_decoded_results_perf_metrics_free(metrics);
            }
            if (results != IntPtr.Zero)
            {
                OpenVinoGenAiNative.ov_genai_decoded_results_free(results);
            }
        }
    }

    private static (int Count, DateTime MaxWriteUtc) SnapshotCacheBlobs(string cacheDir)
    {
        if (!Directory.Exists(cacheDir))
        {
            return (0, DateTime.MinValue);
        }

        int count = 0;
        DateTime maxWrite = DateTime.MinValue;
        foreach (string file in Directory.EnumerateFiles(cacheDir, "*", SearchOption.AllDirectories))
        {
            var fi = new FileInfo(file);
            if (fi.Length > 0)
            {
                count++;
                if (fi.LastWriteTimeUtc > maxWrite)
                {
                    maxWrite = fi.LastWriteTimeUtc;
                }
            }
        }

        return (count, maxWrite);
    }

    private static void ClearCacheBlobs(string cacheDir)
    {
        if (!Directory.Exists(cacheDir))
        {
            return;
        }

        foreach (string file in Directory.EnumerateFiles(cacheDir, "*", SearchOption.AllDirectories))
        {
            try
            {
                FileAttributes attrs = File.GetAttributes(file);
                if ((attrs & FileAttributes.ReadOnly) != 0)
                {
                    File.SetAttributes(file, attrs & ~FileAttributes.ReadOnly);
                }
                File.Delete(file);
            }
            catch
            {
                // Ignore locked files.
            }
        }
    }

    private void FreeNativeHandlesLocked()
    {
        if (_genConfig != IntPtr.Zero)
        {
            OpenVinoGenAiNative.ov_genai_generation_config_free(_genConfig);
            _genConfig = IntPtr.Zero;
        }

        if (_pipeline != IntPtr.Zero)
        {
            OpenVinoGenAiNative.ov_genai_llm_pipeline_free(_pipeline);
            _pipeline = IntPtr.Zero;
        }
    }

    public void Dispose()
    {
        lock (_lifecycleLock)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
        }

        _disposeCts.Cancel();
        bool drained = _opsDrained.Wait(TimeSpan.FromSeconds(5));

        if (drained)
        {
            _gate.Wait();
            try
            {
                FreeNativeHandlesLocked();
            }
            finally
            {
                _gate.Release();
                _gate.Dispose();
                _disposeCts.Dispose();
                _opsDrained.Dispose();
            }
        }
        else if (_gate.Wait(TimeSpan.FromSeconds(1)))
        {
            try
            {
                FreeNativeHandlesLocked();
            }
            finally
            {
                _gate.Release();
            }
        }
    }

    private static class OpenVinoGenAiNative
    {
        private const string DllName = "openvino_genai_c";

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int ov_genai_llm_pipeline_create(
            [MarshalAs(UnmanagedType.LPUTF8Str)] string modelsPath,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string device,
            UIntPtr propertyArgsSize,
            out IntPtr pipe,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string key1,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string val1,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string key2,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string val2,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string key3,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string val3);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void ov_genai_llm_pipeline_free(IntPtr pipe);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int ov_genai_llm_pipeline_generate(
            IntPtr pipe,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string inputs,
            IntPtr config,
            IntPtr streamer,
            out IntPtr results);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int ov_genai_generation_config_create(out IntPtr config);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void ov_genai_generation_config_free(IntPtr config);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int ov_genai_generation_config_set_max_new_tokens(IntPtr config, UIntPtr maxNewTokens);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int ov_genai_generation_config_set_min_new_tokens(IntPtr config, UIntPtr minNewTokens);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int ov_genai_generation_config_set_do_sample(
            IntPtr config,
            [MarshalAs(UnmanagedType.I1)] bool doSample);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int ov_genai_generation_config_set_temperature(IntPtr config, float temperature);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int ov_genai_generation_config_set_top_k(IntPtr config, UIntPtr topK);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int ov_genai_generation_config_set_top_p(IntPtr config, float topP);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int ov_genai_generation_config_set_repetition_penalty(IntPtr config, float repetitionPenalty);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int ov_genai_generation_config_set_eos_token_id(IntPtr config, long eosTokenId);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int ov_genai_generation_config_set_rng_seed(IntPtr config, UIntPtr rngSeed);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int ov_genai_generation_config_validate(IntPtr config);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int ov_genai_decoded_results_get_string(
            IntPtr results,
            byte[]? output,
            ref UIntPtr outputSize);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void ov_genai_decoded_results_free(IntPtr results);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int ov_genai_decoded_results_get_perf_metrics(IntPtr results, out IntPtr metrics);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void ov_genai_decoded_results_perf_metrics_free(IntPtr metrics);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int ov_genai_perf_metrics_get_load_time(IntPtr metrics, out float loadTimeMs);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int ov_genai_perf_metrics_get_num_generation_tokens(IntPtr metrics, out UIntPtr numTokens);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int ov_genai_perf_metrics_get_num_input_tokens(IntPtr metrics, out UIntPtr numTokens);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int ov_genai_perf_metrics_get_ttft(IntPtr metrics, out float mean, out float std);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int ov_genai_perf_metrics_get_tpot(IntPtr metrics, out float mean, out float std);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int ov_genai_perf_metrics_get_throughput(IntPtr metrics, out float mean, out float std);
    }

    private static ulong MixSeed64(ulong z)
    {
        z += 0x9E3779B97F4A7C15UL;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        return z ^ (z >> 31);
    }
}

public static class LlmResponseParser
{
    public const int MaxLineLength = 140;

    private static readonly Regex ChatMlTokenRegex = new(
        @"<\|im_start\|>(?:system|user|assistant|tool)?|<\|im_end\|>|<\|endoftext\|>|<\|eot_id\|>|<\|end\|>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex BrTagRegex = new(
        @"</?br\s*/?>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex StrayHtmlTagRegex = new(
        @"</?[a-zA-Z][a-zA-Z0-9]*(?:\s+[^>\r\n]{0,32})?\s*/?>",
        RegexOptions.Compiled);

    private static readonly Regex InlineLanguageLabelLeakageRegex = new(
        @"(?:\s*[,;|]+\s*|\s+)?\b(?:DE|EN|ES)\s*:.*$",
        RegexOptions.Compiled);

    private static readonly Regex CodeFenceLineRegex = new(
        @"^(?:```|~~~)[a-zA-Z0-9_-]*$",
        RegexOptions.Compiled);

    private static readonly Regex LabeledLineRegex = new(
        @"^(?:\d+[.)]\s+)?(?:\*{1,2}|_{1,2})?(?:\[(?<lbl>DE|GERMAN|DEUTSCH|EN|ENGLISH|ENGLISCH|ES|SPANISH|ESPAÑOL|ESPANOL|DISPLAY|TEXT|SUBTITLE)\](?:\*{1,2}|_{1,2})?\s*(?:[:\-]\s*(?:\*{1,2}|_{1,2})?)?|(?<lbl>DE|GERMAN|DEUTSCH|EN|ENGLISH|ENGLISCH|ES|SPANISH|ESPAÑOL|ESPANOL|DISPLAY|TEXT|SUBTITLE)(?:\*{1,2}|_{1,2})?\s*[:\-]\s*(?:\*{1,2}|_{1,2})?)\s*(?<val>.*)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex MetaCommentaryRegex = new(
        @"^(?:\d+[.)]\s+)?(?:\*{1,2}|_{1,2})?(?:Notes?|Explanations?|Translations?|Commentary|Comments?|Outputs?|Responses?|Summary|Context|Hints?|Disclaimers?|Warnings?|Reminders?|Analysis|Reasoning|Remarks?)(?:\*{1,2}|_{1,2})?\s*[:\-]|^(?:Here\s+is|Here's|Sure,|Certainly,)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex PromptFieldLeakageRegex = new(
        @"(?:^|[\s,;|]+)(?:(?:Body|Vessel|Speaker|Situation|Telemetry|Event|Crew)\s*:|(?:CommNet|FuelFraction|DynamicPressure|GeeForce)\s*=).*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SnakeCaseTokenRegex = new(
        @"(?:^|\s)[\p{L}\p{N}]+(?:_[\p{L}\p{N}]+)+(?:\p{P}*)?(?=\s|$)",
        RegexOptions.Compiled);

    public static LlmChatterResult Parse(
        string? rawOutput,
        DisplayLanguage activeLanguage,
        FlightEventType eventType,
        TelemetrySnapshot telemetry,
        SpeakerRole speakerRole,
        string speakerName,
        string? details,
        string deviceUsed,
        bool cacheHit)
    {
        ArgumentNullException.ThrowIfNull(telemetry);

        LlmChatterResult fallback = LlmFallbackTemplates.Generate(
            eventType,
            telemetry,
            speakerRole,
            speakerName,
            details,
            rawOutput ?? string.Empty,
            deviceUsed,
            cacheHit);

        if (string.IsNullOrWhiteSpace(rawOutput))
        {
            return fallback;
        }

        string strippedTokens = ChatMlTokenRegex.Replace(rawOutput, string.Empty);
        strippedTokens = BrTagRegex.Replace(strippedTokens, "\n");

        var rawLines = new List<string>();
        foreach (string rawLine in strippedTokens.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            string trimmed = rawLine.Trim();
            if (CodeFenceLineRegex.IsMatch(trimmed))
            {
                continue;
            }

            string noInlineFence = trimmed
                .Replace("```", string.Empty, StringComparison.Ordinal)
                .Replace("~~~", string.Empty, StringComparison.Ordinal);

            string normalized = StripBulletAndWhitespace(noInlineFence);
            if (!string.IsNullOrWhiteSpace(normalized))
            {
                rawLines.Add(normalized);
            }
        }

        string? de = null;
        string? en = null;
        string? es = null;
        string? display = null;
        bool sawDeLabel = false;
        bool sawEnLabel = false;
        bool sawEsLabel = false;
        var unlabeled = new List<string>();

        foreach (string line in rawLines)
        {
            if (TryMatchLabeled(line, out string canonicalLabel, out string labelVal))
            {
                switch (canonicalLabel)
                {
                    case "DE":
                        sawDeLabel = true;
                        if (!string.IsNullOrWhiteSpace(labelVal))
                        {
                            de ??= labelVal;
                        }
                        break;
                    case "EN":
                        sawEnLabel = true;
                        if (!string.IsNullOrWhiteSpace(labelVal))
                        {
                            en ??= labelVal;
                        }
                        break;
                    case "ES":
                        sawEsLabel = true;
                        if (!string.IsNullOrWhiteSpace(labelVal))
                        {
                            es ??= labelVal;
                        }
                        break;
                    case "DISPLAY":
                        if (!string.IsNullOrWhiteSpace(labelVal))
                        {
                            display ??= labelVal;
                        }
                        break;
                }
            }
            else if (!IsMetaCommentary(line))
            {
                unlabeled.Add(line);
            }
        }

        bool usedFallback = false;

        if (display != null)
        {
            if (activeLanguage == DisplayLanguage.De && string.IsNullOrWhiteSpace(de))
            {
                de = display;
            }
            else if (activeLanguage == DisplayLanguage.En && string.IsNullOrWhiteSpace(en))
            {
                en = display;
            }
        }

        // Strict 2-line fallback support (e.g. DISPLAY + ES, or 2 unlabeled lines)
        if (de == null && en == null && es == null && !sawDeLabel && !sawEnLabel && !sawEsLabel && unlabeled.Count >= 2)
        {
            if (activeLanguage == DisplayLanguage.De)
            {
                de = unlabeled[0];
            }
            else
            {
                en = unlabeled[0];
            }

            if (IsUsableUnlabeledSpanish(unlabeled[1]))
            {
                es = unlabeled[1];
            }
            usedFallback = true;
        }
        else if (!sawEsLabel && es == null && unlabeled.Count >= 1 && (de != null || en != null))
        {
            for (int i = unlabeled.Count - 1; i >= 0; i--)
            {
                if (IsUsableUnlabeledSpanish(unlabeled[i]))
                {
                    es = unlabeled[i];
                    break;
                }
            }
        }

        de = SanitizeLine(de);
        en = SanitizeLine(en);
        es = SanitizeLine(es);

        if (IsInvalidOrIdentifierLine(de) || LooksPurelyEnglish(de) || LooksNonGerman(de))
        {
            de = fallback.TextDe;
            usedFallback = true;
        }

        if (IsInvalidOrIdentifierLine(en) || LooksNonEnglish(en))
        {
            en = fallback.TextEn;
            usedFallback = true;
        }

        if (string.Equals(de, en, StringComparison.OrdinalIgnoreCase))
        {
            if (activeLanguage == DisplayLanguage.De)
            {
                en = fallback.TextEn;
            }
            else
            {
                de = fallback.TextDe;
            }
            usedFallback = true;
        }

        if (IsInvalidOrIdentifierLine(es) ||
            LooksNonSpanish(es) ||
            string.Equals(es, en, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(es, de, StringComparison.OrdinalIgnoreCase))
        {
            es = fallback.SpanishText;
            usedFallback = true;
        }

        return new LlmChatterResult(
            TextDe: de,
            TextEn: en,
            SpanishText: es,
            UsedFallback: usedFallback,
            RawOutput: rawOutput,
            DeviceUsed: deviceUsed,
            CacheHit: cacheHit);
    }

    private static string StripBulletAndWhitespace(string line)
    {
        string s = line.Trim();
        while (s.StartsWith("- ", StringComparison.Ordinal) ||
               s.StartsWith("* ", StringComparison.Ordinal) ||
               s.StartsWith("• ", StringComparison.Ordinal))
        {
            s = s[2..].Trim();
        }
        return s;
    }

    private static bool TryMatchLabeled(string line, out string canonicalLabel, out string value)
    {
        Match m = LabeledLineRegex.Match(line);
        if (!m.Success)
        {
            canonicalLabel = string.Empty;
            value = string.Empty;
            return false;
        }

        string rawLabel = m.Groups["lbl"].Value.ToUpperInvariant();
        canonicalLabel = rawLabel switch
        {
            "DE" or "GERMAN" or "DEUTSCH" => "DE",
            "EN" or "ENGLISH" or "ENGLISCH" => "EN",
            "ES" or "SPANISH" or "ESPAÑOL" or "ESPANOL" => "ES",
            _ => "DISPLAY"
        };

        value = m.Groups["val"].Value.Trim();
        return true;
    }

    private static bool IsMetaCommentary(string line)
    {
        return MetaCommentaryRegex.IsMatch(line);
    }

    private static bool IsUsableUnlabeledSpanish(string line)
    {
        if (string.IsNullOrWhiteSpace(line) || IsMetaCommentary(line))
        {
            return false;
        }

        string sanitized = SanitizeLine(line);
        return !IsInvalidOrIdentifierLine(sanitized) && !LooksNonSpanish(sanitized);
    }

    private static bool HasAnyLetter(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return false;
        }

        foreach (char c in value)
        {
            if (char.IsLetter(c))
            {
                return true;
            }
        }
        return false;
    }

    private static readonly HashSet<string> GermanWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "der", "die", "das", "den", "dem", "des", "ein", "eine", "einer", "einen", "einem", "eines",
        "und", "oder", "aber", "nicht", "kein", "keine", "keinen", "ist", "sind", "war", "waren",
        "wird", "werden", "hat", "haben", "kann", "muss", "soll", "auf", "bei", "mit", "von", "vom",
        "zu", "zum", "zur", "im", "am", "an", "aus", "vor", "nach", "bis", "durch", "ohne",
        "alle", "alles", "wir", "uns", "unsere", "unser", "ihr", "sie", "es", "hier", "jetzt", "noch",
        "sehr", "gut", "klar", "sauber", "stabil", "bereit", "aktiv", "voll", "vollem", "schub",
        "triebwerk", "triebwerke", "stufe", "stufen", "trennung", "treibstoff", "reserve", "reserven",
        "umlaufbahn", "bahn", "höhe", "geschwindigkeit", "druck", "belastung", "start", "startrampe",
        "abheben", "landung", "aufsetzen", "wiedereintritt", "funk", "funkspruch", "kontakt", "verbindung",
        "meldung", "warnung", "achtung", "systeme", "sonde", "kapsel", "besatzung", "kurs", "manöver",
        "zündet", "zündung", "läuft", "bleibt", "steigt", "sinkt", "erreicht", "bestätigt",
        "abgeschlossen", "unterbrochen", "gemessen", "wiederhergestellt", "schwerefeld", "wasserung",
        "andocken", "abdocken", "schleuse", "luke", "bergung", "notfall", "notfallmeldung",
        "routinemeldung", "sektor", "bereich", "steigflug", "sinkflug", "flug", "brennt", "zweite",
        "erste", "dritte", "nächste", "planmäßig", "regulär", "ruhig", "daten", "übertragen",
        "empfangen", "prüfen", "kontrolle", "bodenkontrolle", "leitstand", "anzeige", "alles",
        "stufentrennung", "haupttriebwerk", "haupttriebwerksabschaltung", "hitzeschild", "funkstille"
    };

    private static readonly HashSet<string> EnglishOnlyWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "the", "is", "are", "was", "were", "be", "been", "being", "have", "has", "had",
        "do", "does", "did", "will", "would", "can", "could", "should", "with", "for", "from",
        "into", "onto", "upon", "about", "through", "during", "before", "after", "above", "below",
        "between", "around", "over", "under", "near", "and", "or", "but", "not", "no", "all",
        "every", "each", "our", "we", "you", "they", "it", "its", "this", "that", "these", "those",
        "confirm", "confirmed", "confirming", "check", "checking", "checked", "keep", "kept",
        "busy", "orbital", "maneuvers", "efficiency", "high", "low", "fuel", "engine", "engines",
        "stage", "separation", "launch", "liftoff", "landing", "touchdown", "reentry", "altitude",
        "speed", "velocity", "pressure", "thrust", "burn", "burning", "ignition", "achieved",
        "stable", "steady", "systems", "good", "clear", "safe", "ready", "crew", "vessel", "probe",
        "signal", "radio", "mission", "control", "passing", "climbing", "descending", "remaining",
        "monitoring", "telemetry", "looking", "looks", "report", "reporting", "complete", "completed",
        "warning", "caution", "alert", "emergency", "impact", "blackout", "comms", "communications",
        "flight", "aboard", "ahead", "smooth", "smoothly", "hold", "holding", "going", "getting",
        "running", "working", "staying", "flying", "on", "at", "by", "to", "of", "as", "up",
        "down", "out", "off", "now", "here", "there", "very", "well"
    };

    private static readonly HashSet<string> UnambiguousGermanWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "der", "das", "den", "dem", "des", "ein", "eine", "einer", "einen", "einem", "eines",
        "und", "oder", "aber", "nicht", "kein", "keine", "keinen", "ist", "sind", "waren",
        "wird", "werden", "wurde", "wurden", "haben", "kann", "muss", "soll", "auf", "bei", "mit", "von", "vom",
        "zu", "zum", "zur", "am", "aus", "vor", "nach", "bis", "durch", "ohne",
        "alle", "alles", "wir", "uns", "unsere", "unser", "ihr", "sie", "hier", "jetzt", "noch",
        "sehr", "klar", "sauber", "stabil", "bereit", "aktiv", "voll", "vollem", "schub",
        "triebwerk", "triebwerke", "stufe", "stufen", "trennung", "treibstoff", "reserven",
        "umlaufbahn", "bahn", "höhe", "geschwindigkeit", "druck", "belastung", "startrampe",
        "abheben", "landung", "aufsetzen", "wiedereintritt", "funkspruch", "kontakt", "verbindung",
        "meldung", "warnung", "achtung", "systeme", "sonde", "kapsel", "besatzung", "kurs", "manöver",
        "zündet", "zündung", "läuft", "bleibt", "bleiben", "steigt", "steigen", "sinkt", "sinken",
        "erreicht", "bestätigt", "abgeschlossen", "unterbrochen", "gemessen", "wiederhergestellt",
        "schwerefeld", "wasserung", "andocken", "abdocken", "schleuse", "luke", "bergung", "notfall",
        "notfallmeldung", "routinemeldung", "sektor", "bereich", "steigflug", "sinkflug", "flug",
        "brennt", "zweite", "erste", "dritte", "nächste", "planmäßig", "regulär", "ruhig", "daten",
        "übertragen", "empfangen", "prüfen", "kontrolle", "bodenkontrolle", "leitstand", "anzeige",
        "stufentrennung", "haupttriebwerk", "haupttriebwerksabschaltung", "hitzeschild", "funkstille",
        "beträgt", "orbitale", "stationierung", "fliegt", "fliegen", "schubkraft"
    };

    private static readonly HashSet<string> SpanishOnlyWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "el", "la", "los", "las", "una", "unos", "unas", "del", "con", "por", "para", "sobre",
        "hacia", "desde", "entre", "hasta", "según", "pero", "que", "está", "están", "fue",
        "han", "hemos", "tenemos", "vamos", "estamos", "todo", "todos", "toda", "todas", "muy",
        "bien", "ahora", "aquí", "listo", "lista", "confirmado", "confirmada", "confirmamos",
        "despegue", "despegamos", "órbita", "orbita", "etapa", "etapas", "separación", "separacion",
        "motores", "encendido", "encendemos", "apagado", "combustible", "nave", "cápsula", "capsula",
        "sonda", "tripulación", "tripulacion", "misión", "mision", "altitud", "velocidad", "presión",
        "presion", "trayectoria", "aterrizaje", "reentrada", "escudo", "térmico", "termico",
        "señal", "senal", "telemetría", "telemetria", "comunicación", "comunicacion", "sistemas",
        "nominales", "estable", "estables", "limpio", "limpia", "suave", "suavemente", "atención",
        "atencion", "cuidado", "emergencia", "alerta", "alrededor", "planeta", "superficie",
        "óptimo", "optimo", "completamente", "correctamente", "alcanzada", "alcanzado", "alcanzó",
        "alcanzo", "vuelo", "volando", "subiendo", "bajando", "aceleración", "aceleracion",
        "gravedad", "parámetros", "parametros", "estación", "estacion", "antena", "batería",
        "bateria", "reserva", "reservas", "consumo", "maniobra", "maniobras", "acoplamiento",
        "escotilla", "rescate", "sin", "problemas", "anomalías", "anomalias", "fuego", "potencia"
    };

    private static readonly HashSet<string> SpanishSharedEnglishExclusions = new(StringComparer.OrdinalIgnoreCase)
    {
        "no", "control", "radio", "orbital"
    };

    internal static bool IsInvalidOrIdentifierLine(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || !HasAnyLetter(value))
        {
            return true;
        }

        string[] words = value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length < 2)
        {
            return true;
        }

        return SnakeCaseTokenRegex.IsMatch(value);
    }

    internal static bool LooksNonEnglish(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        foreach (char ch in text)
        {
            if (ch is 'ä' or 'ö' or 'ü' or 'ß' or 'Ä' or 'Ö' or 'Ü' or
                'á' or 'é' or 'í' or 'ó' or 'ú' or 'ñ' or 'Á' or 'É' or 'Í' or 'Ó' or 'Ú' or 'Ñ' or '¿' or '¡')
            {
                return true;
            }
        }

        string[] tokens = Regex.Split(text, @"[^\p{L}]+")
            .Where(t => !string.IsNullOrEmpty(t))
            .ToArray();
        if (tokens.Length == 0)
        {
            return false;
        }

        int germanHits = 0;
        int spanishHits = 0;
        int englishHits = 0;

        foreach (string tok in tokens)
        {
            if (UnambiguousGermanWords.Contains(tok) || HasGermanSuffix(tok))
            {
                germanHits++;
            }
            if (SpanishOnlyWords.Contains(tok))
            {
                spanishHits++;
            }
            if (EnglishOnlyWords.Contains(tok))
            {
                englishHits++;
            }
        }

        if (germanHits >= 2 || spanishHits >= 2)
        {
            return true;
        }

        return (germanHits >= 1 || spanishHits >= 1) && englishHits == 0;
    }

    internal static bool LooksNonSpanish(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        int spanishDiacritics = 0;
        foreach (char ch in text)
        {
            if (ch is 'ä' or 'ö' or 'ß' or 'Ä' or 'Ö')
            {
                return true;
            }
            if (ch is 'á' or 'é' or 'í' or 'ó' or 'ú' or 'ñ' or 'Á' or 'É' or 'Í' or 'Ó' or 'Ú' or 'Ñ' or '¿' or '¡')
            {
                spanishDiacritics++;
            }
        }

        string[] tokens = Regex.Split(text, @"[^\p{L}]+")
            .Where(t => !string.IsNullOrEmpty(t))
            .ToArray();
        if (tokens.Length == 0)
        {
            return false;
        }

        int germanHits = 0;
        int strictEnglishHits = 0;
        int spanishHits = spanishDiacritics > 0 ? 2 : 0;

        foreach (string tok in tokens)
        {
            if (UnambiguousGermanWords.Contains(tok) || HasGermanSuffix(tok))
            {
                germanHits++;
            }
            if (SpanishOnlyWords.Contains(tok))
            {
                spanishHits++;
            }
            if (EnglishOnlyWords.Contains(tok) && !SpanishSharedEnglishExclusions.Contains(tok))
            {
                strictEnglishHits++;
            }
        }

        if (germanHits >= 2 || (germanHits >= 1 && spanishHits == 0))
        {
            return true;
        }

        if (strictEnglishHits >= 2 && spanishHits == 0)
        {
            return true;
        }

        return strictEnglishHits >= 3 && strictEnglishHits > spanishHits;
    }

    internal static bool LooksNonGerman(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        foreach (char ch in text)
        {
            if (ch is 'á' or 'é' or 'í' or 'ó' or 'ú' or 'ñ' or 'Á' or 'É' or 'Í' or 'Ó' or 'Ú' or 'Ñ' or '¿' or '¡')
            {
                return true;
            }
        }

        string[] tokens = Regex.Split(text, @"[^\p{L}]+")
            .Where(t => !string.IsNullOrEmpty(t))
            .ToArray();
        if (tokens.Length == 0)
        {
            return false;
        }

        int germanHits = 0;
        int spanishHits = 0;
        foreach (string tok in tokens)
        {
            if (GermanWords.Contains(tok) || HasGermanSuffix(tok))
            {
                germanHits++;
            }
            if (SpanishOnlyWords.Contains(tok))
            {
                spanishHits++;
            }
        }

        return spanishHits >= 2 && germanHits == 0;
    }

    private static bool HasGermanSuffix(string tok) =>
        tok.Length >= 5 &&
        (tok.EndsWith("ung", StringComparison.OrdinalIgnoreCase) ||
         tok.EndsWith("keit", StringComparison.OrdinalIgnoreCase) ||
         tok.EndsWith("heit", StringComparison.OrdinalIgnoreCase) ||
         tok.EndsWith("schaft", StringComparison.OrdinalIgnoreCase));

    internal static bool LooksPurelyEnglish(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        foreach (char ch in text)
        {
            if (ch is 'ä' or 'ö' or 'ü' or 'ß' or 'Ä' or 'Ö' or 'Ü')
            {
                return false;
            }
        }

        string[] tokens = Regex.Split(text, @"[^\p{L}]+")
            .Where(t => !string.IsNullOrEmpty(t))
            .ToArray();
        if (tokens.Length == 0)
        {
            return false;
        }

        int germanHits = 0;
        int englishHits = 0;
        foreach (string tok in tokens)
        {
            if (GermanWords.Contains(tok) || HasGermanSuffix(tok))
            {
                germanHits++;
            }
            if (EnglishOnlyWords.Contains(tok))
            {
                englishHits++;
            }
        }

        if (germanHits > 0)
        {
            return false;
        }

        return englishHits >= 2;
    }

    private static string SanitizeLine(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        string collapsed = string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).Trim();

        // Strip inline and boundary markdown bold/underline/italic markers (`**`, `*`, `__`, boundary `_`)
        collapsed = collapsed
            .Replace("**", string.Empty, StringComparison.Ordinal)
            .Replace("*", string.Empty, StringComparison.Ordinal)
            .Replace("__", string.Empty, StringComparison.Ordinal);
        collapsed = Regex.Replace(collapsed, @"(?<!\w)_|_(?!\w)", string.Empty);

        // Strip leaked prompt telemetry/context fields (`Body:`, `Vessel:`, `Speaker:`, `Situation:`, `Telemetry:`, `CommNet=`, etc.)
        collapsed = PromptFieldLeakageRegex.Replace(collapsed, string.Empty);

        // Strip any residual <br> / stray simple HTML tags and trailing inline DE:/EN:/ES: labels
        collapsed = BrTagRegex.Replace(collapsed, " ");
        collapsed = StrayHtmlTagRegex.Replace(collapsed, " ");
        collapsed = InlineLanguageLabelLeakageRegex.Replace(collapsed, string.Empty);

        // Normalize typographic quotes to ASCII double-quote and remove mid-line `",` / `,"` artifacts
        collapsed = collapsed
            .Replace('“', '"')
            .Replace('”', '"')
            .Replace('„', '"')
            .Replace('«', '"')
            .Replace('»', '"');
        collapsed = Regex.Replace(collapsed, @"([.!?])\s*""+\s*,", "$1 ");
        collapsed = Regex.Replace(collapsed, @"([.!?])\s*'+\s*,", "$1 ");
        collapsed = Regex.Replace(collapsed, @"""\s*,", ", ");
        collapsed = Regex.Replace(collapsed, @",\s*""", ", ");
        collapsed = Regex.Replace(collapsed, @"'\s*,", ", ");
        collapsed = Regex.Replace(collapsed, @",\s*'", ", ");
        collapsed = Regex.Replace(collapsed, @",\s*,+", ",");
        collapsed = Regex.Replace(collapsed, @"\s+,", ",");
        collapsed = Regex.Replace(collapsed, @"\s+([.!?])", "$1");

        collapsed = string.Join(' ', collapsed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).Trim();

        string prev;
        do
        {
            prev = collapsed;
            collapsed = collapsed.Trim('*', '_', '"', '\'', ',', ';', ' ');
        }
        while (collapsed != prev && collapsed.Length > 0);

        if (collapsed.Contains('"', StringComparison.Ordinal))
        {
            collapsed = collapsed.Replace("\"", string.Empty, StringComparison.Ordinal).Trim();
        }

        if (collapsed.Length > MaxLineLength)
        {
            int cut = collapsed.LastIndexOf(' ', MaxLineLength - 1);
            if (cut < MaxLineLength / 2)
            {
                cut = MaxLineLength - 1;
            }
            collapsed = collapsed[..cut].TrimEnd(',', ';', ':', ' ') + ".";
        }

        return collapsed;
    }
}

public static class LlmFallbackTemplates
{
    private static readonly CultureInfo GermanCulture = CultureInfo.GetCultureInfo("de-DE");

    public static LlmChatterResult Generate(
        FlightEventType eventType,
        TelemetrySnapshot telemetry,
        SpeakerRole speakerRole,
        string speakerName,
        string? details,
        string rawOutput = "",
        string deviceUsed = "Fallback",
        bool cacheHit = false)
    {
        string vessel = string.IsNullOrWhiteSpace(telemetry.VesselName) ? "Kerbal Eins" : telemetry.VesselName.Trim();
        string body = string.IsNullOrWhiteSpace(telemetry.BodyName) ? "Kerbin" : telemetry.BodyName.Trim();
        string speaker = string.IsNullOrWhiteSpace(speakerName) ? "CapCom" : speakerName.Trim();
        double altKm = telemetry.AltitudeM / 1000.0;
        double fuelPct = Math.Clamp(telemetry.FuelFraction, 0, 1) * 100.0;

        (string de, string en, string es) = eventType switch
        {
            FlightEventType.Launch => (
                $"{speaker}: Startsequenz auf {vessel} aktiv, Triebwerke auf vollem Schub.",
                $"{speaker}: Launch sequence active on {vessel}, main engines at full thrust.",
                $"Atención control de misión, despegamos en {vessel} con potencia máxima de motores."),
            FlightEventType.Liftoff => (
                $"{vessel} hat die Startrampe verlassen, Steigflug über {body} läuft sauber.",
                $"{vessel} has cleared the launch tower, ascent over {body} looks nominal.",
                $"Confirmamos despegue limpio sobre la torre, ascenso inicial completamente estable y nominal."),
            FlightEventType.MaxQ => (
                string.Create(GermanCulture, $"Max-Q erreicht bei {telemetry.DynamicPressureKpa:F0} kPa, Strukturbelastung bleibt im grünen Bereich."),
                FormattableString.Invariant($"Passing Max-Q at {telemetry.DynamicPressureKpa:F0} kPa, structural loads remain nominal."),
                $"Atravesando máxima presión dinámica sin anomalías, estructura y telemetría en rango verde."),
            FlightEventType.StageSeparation => (
                $"Stufentrennung bestätigt, nächste Triebwerksstufe von {vessel} zündet sauber.",
                $"Stage separation confirmed, next propulsion stage on {vessel} is igniting cleanly.",
                $"Separación de etapa confirmada sin problemas, encendemos el motor de la siguiente fase."),
            FlightEventType.Meco => (
                string.Create(GermanCulture, $"Haupttriebwerksabschaltung bei {altKm:F1} km Höhe über {body} bestätigt."),
                FormattableString.Invariant($"Main engine cutoff confirmed at {altKm:F1} km altitude above {body}."),
                $"Corte de motor principal confirmado, estamos en trayectoria balística estable sobre el horizonte."),
            FlightEventType.OrbitAchieved => (
                string.Create(GermanCulture, $"{speaker}: Stabiler Orbit um {body} in {altKm:F0} km Höhe erfolgreich erreicht."),
                FormattableString.Invariant($"{speaker}: Stable orbit around {body} achieved at {altKm:F0} km altitude."),
                $"Confirmamos órbita estable alcanzada, todos los sistemas de navegación responden perfectamente."),
            FlightEventType.OrbitEscaped => (
                $"{vessel} verlässt die Umlaufbahn von {body} auf Fluchtkurs.",
                $"{vessel} has achieved escape trajectory from {body} orbit.",
                $"Trayectoria de escape confirmada, abandonamos la esfera gravitacional con rumbo exacto."),
            FlightEventType.SoiChanged => (
                $"Eintritt in das Schwerefeld von {body}, Bahnverfolgung aktualisiert.",
                $"Entered sphere of influence of {body}, trajectory tracking updated.",
                $"Hemos entrado en nueva zona gravitacional, actualizando telemetría orbital y parámetros de vuelo."),
            FlightEventType.LowFuel => (
                string.Create(GermanCulture, $"Warnung: Treibstoffreserve auf {vessel} unter {fuelPct:F0} Prozent gefallen."),
                FormattableString.Invariant($"Caution: Fuel reserves on {vessel} down to {fuelPct:F0} percent."),
                $"Atención equipo de vuelo, reserva de combustible baja, monitoreando consumo restante con cuidado."),
            FlightEventType.HardReentry => (
                string.Create(GermanCulture, $"Starke Verzögerung beim Wiedereintritt über {body}, {telemetry.GeeForce:F1} G gemessen."),
                FormattableString.Invariant($"High-G atmospheric entry over {body}, pulling {telemetry.GeeForce:F1} Gs."),
                $"Entrada atmosférica intensa con alta aceleración, escudo térmico resistiendo temperatura nominal."),
            FlightEventType.PlasmaBlackoutEnter => (
                $"Ionisationsplasma unterbricht den Funkkontakt zu {vessel}.",
                $"Ionization plasma is blocking radio contact with {vessel}.",
                $"Entrando en zona de plasma caliente, posible pérdida temporal de comunicación por radio."),
            FlightEventType.PlasmaBlackoutExit => (
                $"Funkkontakt zu {vessel} nach Plasma-Blackout wiederhergestellt.",
                $"Radio signal with {vessel} reacquired after plasma blackout.",
                $"Señal de radio recuperada tras el apagón de plasma, toda la telemetría vuelve en línea."),
            FlightEventType.Landing => (
                $"Aufsetzen auf {body} bestätigt, Landestützen von {vessel} halten stabil.",
                $"Touchdown on {body} confirmed, landing gear on {vessel} is stable.",
                $"Contacto confirmado sobre la superficie, motores apagados y nave completamente asegurada."),
            FlightEventType.Splashdown => (
                $"Wasserung von {vessel} erfolgreich, Bergungsschiff nimmt Kurs auf.",
                $"Splashdown of {vessel} confirmed, recovery vessel moving in.",
                $"Amerizaje confirmado en el océano, cápsula flotando estable y equipo de rescate en camino."),
            FlightEventType.Docking => (
                $"Andockmanöver abgeschlossen, Schleusendruck und Dichtungen sind stabil.",
                $"Hard capture confirmed, docking seals and pressure checks are nominal.",
                $"Acoplamiento completado con éxito, compuertas selladas y presión interna totalmente estabilizada."),
            FlightEventType.Undocking => (
                $"Abdocken bestätigt, {vessel} entfernt sich langsam mit Steuerdüsen.",
                $"Undocking confirmed, {vessel} backing away smoothly on thrusters.",
                $"Desacoplamiento confirmado, nos alejamos suavemente usando propulsores de maniobra orbital."),
            FlightEventType.Eva => (
                $"{speaker} verlässt die Luftschleuse zum Außenbordeinsatz bei {body}.",
                $"{speaker} exiting airlock for extravehicular activity near {body}.",
                $"Saliendo de la escotilla para actividad extravehicular, traje espacial con presión completamente normal."),
            FlightEventType.BoardVessel => (
                $"{speaker} ist sicher zurück an Bord von {vessel}, Luke geschlossen.",
                $"{speaker} safely back aboard {vessel}, cabin hatch is sealed.",
                $"Tripulante de regreso dentro de la cabina, escotilla cerrada y presión estabilizada."),
            FlightEventType.ScienceTransmission => (
                $"Wissenschaftsdaten von {body} werden über CommNet übertragen.",
                $"Transmitting scientific experiment telemetry from {body} via CommNet.",
                $"Transmitiendo paquetes de telemetría científica hacia la estación terrestre sin errores."),
            FlightEventType.Recovery => (
                $"Bergung von {vessel} abgeschlossen, Crew und Proben wohlbehalten zurück.",
                $"Recovery of {vessel} complete, crew and science safely returned.",
                $"Recuperación completada con éxito, toda la tripulación regresó sana y salva a base."),
            FlightEventType.Crash => telemetry.IsManned
                ? (
                    $"{speaker}: Achtung, Einschlag oder Bauteilschaden an {vessel} über {body}, Besatzung ist unverletzt.",
                    $"{speaker}: Caution, impact or part damage on {vessel} near {body}, crew is safe.",
                    $"Atención control de misión, sufrimos un impacto estructural en la nave pero toda la tripulación está bien.")
                : (
                    $"Notfallmeldung: Struktureller Verlust von {vessel} auf {body} registriert.",
                    $"Emergency alert: Structural impact detected for {vessel} on {body}.",
                    $"Alerta crítica en telemetría, detectado impacto estructural fuerte durante la maniobra final."),
            FlightEventType.ProbeTelemetry => (
                $"Unbemannte Sonde {vessel} meldet regulären Telemetrie-Status bei {body}.",
                $"Unmanned probe {vessel} reporting nominal telemetry near {body}.",
                $"Estación de seguimiento confirma telemetría nominal de la sonda espacial en ruta."),
            FlightEventType.ManualTest => (
                $"{speaker}: Funktest über Kerbal Mission Control, alle Systeme auf {body} bereit.",
                $"{speaker}: Radio check on Kerbal Mission Control, all systems near {body} nominal.",
                $"Prueba de radio de control de misión, señal clara y todos los sistemas listos."),
            _ => (
                $"{speaker}: Routinemeldung von {vessel} im Sektor {body}, alles im grünen Bereich.",
                $"{speaker}: Routine check-in from {vessel} near {body}, all systems nominal.",
                $"Control de misión informa vuelo estable y tranquilo, todos los instrumentos operando normalmente.")
        };

        return new LlmChatterResult(
            TextDe: de,
            TextEn: en,
            SpanishText: es,
            UsedFallback: true,
            RawOutput: rawOutput,
            DeviceUsed: deviceUsed,
            CacheHit: cacheHit);
    }
}
