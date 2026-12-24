using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using KspMissionControl.Companion.Audio;
using KspMissionControl.Companion.Setup;
using KspMissionControl.Contracts;
using OpenVinoSharp;
using SherpaOnnx;

namespace KspMissionControl.Companion.Inference;

public sealed record TtsOptions(
    string ModelsDir,
    int NumThreads = 2,
    bool AttemptNpuProbe = true,
    int TargetSampleRate = KerbaleseDsp.SampleRate);

public sealed record TtsVoiceProfile(
    string VoiceId,
    int SpeakerId,
    float Speed,
    double PitchShiftSemitones);

public sealed record TtsNpuProbeResult(
    bool NpuSupported,
    string Device,
    string Reason);

public sealed record TtsSynthesisResult(
    float[] Samples44100Hz,
    int SampleRate,
    string VoiceId,
    int SpeakerId,
    string DeviceUsed,
    string FallbackReason);

public interface ITtsNpuProbe
{
    TtsNpuProbeResult Probe(string onnxModelPath);
}

public interface ISpeechSynthesizer
{
    bool IsReady { get; }
    string TtsDevice { get; }
    string TtsFallbackReason { get; }
    string? InitError { get; }

    Task<TtsSynthesisResult> SynthesizeAsync(
        string spanishText,
        SpeakerRole speakerRole,
        string? speakerName = null,
        CancellationToken ct = default);
}

public sealed class OpenVinoTtsNpuProbe : ITtsNpuProbe
{
    public TtsNpuProbeResult Probe(string onnxModelPath)
    {
        if (string.IsNullOrWhiteSpace(onnxModelPath) || !File.Exists(onnxModelPath))
        {
            return new TtsNpuProbeResult(
                NpuSupported: false,
                Device: "CPU",
                Reason: $"Piper ONNX model not found at '{onnxModelPath}' for OpenVINO NPU probe; using org.k2fsa.sherpa.onnx CPU.");
        }

        bool isDynamic = false;
        try
        {
            using var core = new Core();
            IReadOnlyList<string> devices = core.GetAvailableDevices();
            if (!devices.Any(d => string.Equals(d, "NPU", StringComparison.OrdinalIgnoreCase)))
            {
                return new TtsNpuProbeResult(
                    NpuSupported: false,
                    Device: "CPU",
                    Reason: $"OpenVINO NPU device not present (Available: [{string.Join(", ", devices)}]); using org.k2fsa.sherpa.onnx CPU.");
            }

            string nativeOnnxPath = ModelPaths.ToNativePath(onnxModelPath, maxSafeLength: 240);
            using Model model = core.ReadModel(nativeOnnxPath, string.Empty);
            isDynamic = model.IsDynamic();

            using CompiledModel compiled = core.CompileModel(model, "NPU");
            _ = compiled.InputCount;
            return new TtsNpuProbeResult(
                NpuSupported: true,
                Device: "NPU",
                Reason: string.Empty);
        }
        catch (Exception ex)
        {
            string shortMsg = string.Join(' ', ex.Message.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)).Trim();
            return new TtsNpuProbeResult(
                NpuSupported: false,
                Device: "CPU",
                Reason: $"OpenVINO NPU probe rejected Piper VITS ONNX (isDynamic={isDynamic}): {shortMsg}; falling back to org.k2fsa.sherpa.onnx CPU.");
        }
    }
}

public static class VoiceSelector
{
    public const string CapComVoiceId = "vits-piper-es_ES-davefx-medium";
    public const string SharvardVoiceId = "vits-piper-es_ES-sharvard-medium";
    public const string JebVoiceId = "vits-piper-es_MX-ald-medium";
    public const string ValVoiceId = "vits-piper-es_MX-claude-high";

    public static TtsVoiceProfile SelectProfile(SpeakerRole role, string? speakerName)
    {
        if (role == SpeakerRole.MissionControl)
        {
            return new TtsVoiceProfile(CapComVoiceId, SpeakerId: 0, Speed: 1.00f, PitchShiftSemitones: 0.8);
        }

        if (role == SpeakerRole.Probe)
        {
            return new TtsVoiceProfile(CapComVoiceId, SpeakerId: 0, Speed: 1.00f, PitchShiftSemitones: 0.0);
        }

        string lower = (speakerName ?? string.Empty).Trim().ToLowerInvariant();
        if (lower.Contains("val", StringComparison.Ordinal))
        {
            return new TtsVoiceProfile(ValVoiceId, SpeakerId: 0, Speed: 1.08f, PitchShiftSemitones: 4.8);
        }

        if (lower.Contains("jeb", StringComparison.Ordinal))
        {
            return new TtsVoiceProfile(JebVoiceId, SpeakerId: 0, Speed: 1.10f, PitchShiftSemitones: 3.5);
        }

        if (lower.Contains("bill", StringComparison.Ordinal) || role == SpeakerRole.KerbalEngineer)
        {
            return new TtsVoiceProfile(SharvardVoiceId, SpeakerId: 0, Speed: 1.05f, PitchShiftSemitones: 4.2);
        }

        if (lower.Contains("bob", StringComparison.Ordinal) || role == SpeakerRole.KerbalScientist)
        {
            return new TtsVoiceProfile(SharvardVoiceId, SpeakerId: 1, Speed: 1.04f, PitchShiftSemitones: 3.8);
        }

        return new TtsVoiceProfile(JebVoiceId, SpeakerId: 0, Speed: 1.06f, PitchShiftSemitones: 4.0);
    }
}

public sealed class TtsEngine : ISpeechSynthesizer, IDisposable
{
    private readonly TtsOptions _options;
    private readonly ITtsNpuProbe _npuProbe;
    private readonly Action<string> _log;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _lifecycleLock = new();
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly ManualResetEventSlim _opsDrained = new(true);
    private readonly Dictionary<string, (OfflineTts Tts, TtsVoiceSpec Spec)> _voices = new(StringComparer.OrdinalIgnoreCase);

    private int _activeOps;
    private bool _initAttempted;
    private bool _disposed;

    public TtsEngine(
        TtsOptions options,
        ITtsNpuProbe? npuProbe = null,
        Action<string>? log = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _npuProbe = npuProbe ?? new OpenVinoTtsNpuProbe();
        _log = log ?? (_ => { });
    }

    public bool IsReady { get; private set; }
    public string TtsDevice { get; private set; } = string.Empty;
    public string TtsFallbackReason { get; private set; } = string.Empty;
    public string? InitError { get; private set; }
    public IReadOnlyCollection<string> LoadedVoiceIds => _voices.Keys;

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

    public async Task<TtsSynthesisResult> SynthesizeAsync(
        string spanishText,
        SpeakerRole speakerRole,
        string? speakerName = null,
        CancellationToken ct = default)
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

            if (!_initAttempted)
            {
                InitializeCoreLocked();
            }

            if (!IsReady || _voices.Count == 0)
            {
                throw new InvalidOperationException(InitError ?? "TTS engine is not initialized.");
            }

            string cleanText = SanitizeSpeechText(spanishText);
            TtsVoiceProfile profile = VoiceSelector.SelectProfile(speakerRole, speakerName);
            (string resolvedVoiceId, OfflineTts tts, TtsVoiceSpec spec) = ResolveVoiceLocked(profile.VoiceId);

            int maxSid = Math.Max(0, Math.Max(tts.NumSpeakers, spec.SpeakerCount) - 1);
            int sid = Math.Clamp(profile.SpeakerId, 0, maxSid);
            float speed = Math.Clamp(profile.Speed, 0.5f, 2.0f);

            (float[] rawSamples, int rawRate) = await Task.Run(() =>
            {
                OfflineTtsGeneratedAudio audio = tts.Generate(cleanText, speed, sid);
                try
                {
                    float[] src = audio.Samples ?? Array.Empty<float>();
                    float[] copy = new float[src.Length];
                    Array.Copy(src, copy, src.Length);
                    int sr = audio.SampleRate > 0 ? audio.SampleRate : tts.SampleRate;
                    return (copy, sr);
                }
                finally
                {
                    audio.Dispose();
                }
            }, effectiveCt).ConfigureAwait(false);

            float[] at44100 = rawRate == _options.TargetSampleRate
                ? rawSamples
                : KerbaleseDsp.ResampleTo44100(rawSamples, rawRate);

            return new TtsSynthesisResult(
                Samples44100Hz: at44100,
                SampleRate: _options.TargetSampleRate,
                VoiceId: resolvedVoiceId,
                SpeakerId: sid,
                DeviceUsed: TtsDevice,
                FallbackReason: TtsFallbackReason);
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

    public static string SanitizeSpeechText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return "Entendido, control de misión.";
        }

        string cleaned = new string(text.Select(c => (char.IsControl(c) || char.IsWhiteSpace(c)) ? ' ' : c).ToArray());
        cleaned = string.Join(' ', cleaned.Split(' ', StringSplitOptions.RemoveEmptyEntries)).Trim();

        bool hasAlnum = cleaned.Any(char.IsLetterOrDigit);
        return hasAlnum ? cleaned : "Entendido, control de misión.";
    }

    public static void ValidateVoiceDirectoryOrThrow(string voiceDir, string onnxFileName)
    {
        if (string.IsNullOrWhiteSpace(voiceDir) || !Directory.Exists(voiceDir))
        {
            throw new DirectoryNotFoundException($"Piper TTS voice directory not found: '{voiceDir}'.");
        }

        string onnxPath = Path.Combine(voiceDir, onnxFileName);
        if (!File.Exists(onnxPath) || new FileInfo(onnxPath).Length <= 0)
        {
            throw new FileNotFoundException($"Piper ONNX voice model missing or empty: '{onnxPath}'.", onnxPath);
        }

        string tokensPath = Path.Combine(voiceDir, "tokens.txt");
        if (!File.Exists(tokensPath) || new FileInfo(tokensPath).Length <= 0)
        {
            throw new FileNotFoundException($"Piper tokens.txt missing or empty: '{tokensPath}'.", tokensPath);
        }

        string espeakDir = Path.Combine(voiceDir, "espeak-ng-data");
        if (!Directory.Exists(espeakDir))
        {
            throw new DirectoryNotFoundException($"Missing espeak-ng-data directory at '{espeakDir}'.");
        }

        foreach (string req in ModelManifest.RequiredEspeakFiles)
        {
            string reqPath = Path.Combine(espeakDir, req);
            if (!File.Exists(reqPath) || new FileInfo(reqPath).Length <= 0)
            {
                throw new FileNotFoundException($"Missing or empty espeak-ng-data file '{reqPath}'.", reqPath);
            }
        }
    }

    private bool InitializeCoreLocked()
    {
        _initAttempted = true;
        DisposeVoicesLocked();
        IsReady = false;
        InitError = null;

        string modelsDir = ModelPaths.ResolveModelsDir(_options.ModelsDir);
        string ttsRoot = ModelPaths.GetTtsRootDir(modelsDir);

        if (!Directory.Exists(ttsRoot))
        {
            InitError = $"TTS models directory not found at '{ttsRoot}'. Run --setup first.";
            _log($"[TTS] {InitError}");
            return false;
        }

        var validatedSpecs = new List<(TtsVoiceSpec Spec, string VoiceDir, string OnnxPath, string TokensPath, string EspeakDir)>();
        var validationErrors = new List<string>();

        foreach (TtsVoiceSpec spec in ModelManifest.DefaultVoices)
        {
            string voiceDir = ModelPaths.GetVoiceDir(modelsDir, spec);
            try
            {
                ValidateVoiceDirectoryOrThrow(voiceDir, spec.OnnxFileName);
                validatedSpecs.Add((
                    spec,
                    voiceDir,
                    Path.Combine(voiceDir, spec.OnnxFileName),
                    Path.Combine(voiceDir, "tokens.txt"),
                    Path.Combine(voiceDir, "espeak-ng-data")));
            }
            catch (Exception ex)
            {
                validationErrors.Add($"{spec.Id}: {ex.Message}");
            }
        }

        if (validatedSpecs.Count == 0)
        {
            InitError = $"No valid Spanish Piper TTS voices found under '{ttsRoot}'. Errors: {string.Join(" | ", validationErrors)}";
            _log($"[TTS] {InitError}");
            return false;
        }

        if (validationErrors.Count > 0)
        {
            _log($"[TTS] Warning: some secondary Piper voices failed validation and will fall back to installed voices: {string.Join(" | ", validationErrors)}");
        }

        if (_options.AttemptNpuProbe)
        {
            TtsNpuProbeResult probe = _npuProbe.Probe(validatedSpecs[0].OnnxPath);
            TtsDevice = probe.Device;
            TtsFallbackReason = probe.Reason;
            _log($"[TTS] NPU probe result: TtsDevice={TtsDevice} | Reason={(string.IsNullOrEmpty(TtsFallbackReason) ? "NPU supported natively" : TtsFallbackReason)}");
        }
        else
        {
            TtsDevice = "CPU";
            TtsFallbackReason = "NPU probe skipped by configuration; using org.k2fsa.sherpa.onnx CPU.";
            _log($"[TTS] {TtsFallbackReason}");
        }

        int numThreads = Math.Clamp(_options.NumThreads, 1, 8);
        foreach ((TtsVoiceSpec spec, string _, string onnxPath, string tokensPath, string espeakDir) in validatedSpecs)
        {
            try
            {
                var config = new OfflineTtsConfig();
                config.Model.Vits.Model = ModelPaths.ToNativePath(onnxPath, maxSafeLength: 240);
                config.Model.Vits.Tokens = ModelPaths.ToNativePath(tokensPath, maxSafeLength: 240);
                config.Model.Vits.DataDir = ModelPaths.ToNativePath(espeakDir, maxSafeLength: 200);
                config.Model.Vits.NoiseScale = 0.667f;
                config.Model.Vits.NoiseScaleW = 0.8f;
                config.Model.Vits.LengthScale = 1.0f;
                config.Model.NumThreads = numThreads;
                config.Model.Debug = 0;
                config.Model.Provider = "cpu";
                config.MaxNumSentences = 1;

                var tts = new OfflineTts(config);
                _voices[spec.Id] = (tts, spec);
                _log($"[TTS] Loaded Piper voice '{spec.Id}' (SampleRate={tts.SampleRate} Hz, Speakers={tts.NumSpeakers}) on SherpaOnnx CPU ({numThreads} threads).");
            }
            catch (Exception ex)
            {
                _log($"[TTS] Failed to load Piper voice '{spec.Id}': {ex.Message}");
            }
        }

        if (_voices.Count == 0)
        {
            InitError = "All SherpaOnnx OfflineTts initializations failed.";
            return false;
        }

        IsReady = true;
        return true;
    }

    private (string VoiceId, OfflineTts Tts, TtsVoiceSpec Spec) ResolveVoiceLocked(string preferredVoiceId)
    {
        if (_voices.TryGetValue(preferredVoiceId, out (OfflineTts Tts, TtsVoiceSpec Spec) found))
        {
            return (preferredVoiceId, found.Tts, found.Spec);
        }

        if (_voices.TryGetValue(VoiceSelector.CapComVoiceId, out (OfflineTts Tts, TtsVoiceSpec Spec) capCom))
        {
            _log($"[TTS] Requested voice '{preferredVoiceId}' not installed; falling back to '{VoiceSelector.CapComVoiceId}'.");
            return (VoiceSelector.CapComVoiceId, capCom.Tts, capCom.Spec);
        }

        KeyValuePair<string, (OfflineTts Tts, TtsVoiceSpec Spec)> first = _voices.First();
        _log($"[TTS] Requested voice '{preferredVoiceId}' not installed; falling back to '{first.Key}'.");
        return (first.Key, first.Value.Tts, first.Value.Spec);
    }

    private void DisposeVoicesLocked()
    {
        foreach ((OfflineTts tts, _) in _voices.Values)
        {
            try
            {
                tts.Dispose();
            }
            catch
            {
                // Ignore native dispose errors.
            }
        }
        _voices.Clear();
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
                DisposeVoicesLocked();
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
                DisposeVoicesLocked();
            }
            finally
            {
                _gate.Release();
            }
        }
    }
}
