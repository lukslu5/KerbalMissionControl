using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using KspMissionControl.Companion.Audio;
using KspMissionControl.Companion.Inference;
using KspMissionControl.Companion.Setup;
using KspMissionControl.Contracts;

namespace KspMissionControl.Companion.Server;

public enum CompanionRunMode
{
    Serve = 0,
    Setup = 1,
    SelfTestNpu = 2
}

public sealed record CompanionCliOptions(
    CompanionRunMode Mode,
    int Port,
    int? ParentPid,
    string? ModelsDir,
    string? CacheDir,
    string? WavOutDir,
    bool NoAudioDevice,
    bool ShowHelp);

public static class Program
{
    public const int DefaultPort = 18473;

    public static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;

        if (!TryParseArgs(args, out CompanionCliOptions? options, out string? parseError))
        {
            if (!string.IsNullOrEmpty(parseError))
            {
                Console.Error.WriteLine($"Error: {parseError}");
            }
            PrintUsage(Console.Error);
            return 1;
        }

        if (options!.ShowHelp)
        {
            PrintUsage(Console.Out);
            return 0;
        }

        string modelsDir = ModelPaths.ResolveModelsDir(options.ModelsDir);
        string cacheDir = ModelPaths.ResolveCacheDir(options.CacheDir);

        return options.Mode switch
        {
            CompanionRunMode.Setup => await RunSetupAsync(modelsDir, cacheDir).ConfigureAwait(false),
            CompanionRunMode.SelfTestNpu => await RunSelfTestNpuAsync(modelsDir, cacheDir).ConfigureAwait(false),
            _ => await RunServeAsync(options, modelsDir, cacheDir).ConfigureAwait(false)
        };
    }

    public static bool TryParseArgs(string[] args, out CompanionCliOptions? options, out string? error)
    {
        options = null;
        error = null;

        bool serveFlag = false;
        bool setupFlag = false;
        bool selfTestFlag = false;
        bool showHelp = false;
        bool noAudioDevice = false;
        int port = DefaultPort;
        int? parentPid = null;
        string? modelsDir = null;
        string? cacheDir = null;
        string? wavOutDir = null;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            switch (arg)
            {
                case "--help":
                case "-h":
                    showHelp = true;
                    break;
                case "--serve":
                    serveFlag = true;
                    break;
                case "--setup":
                    setupFlag = true;
                    break;
                case "--self-test-npu":
                    selfTestFlag = true;
                    break;
                case "--no-audio-device":
                    noAudioDevice = true;
                    break;
                case "--port":
                    if (!TryReadNextValue(args, ref i, "--port", out string? portVal, out error))
                    {
                        return false;
                    }
                    if (!int.TryParse(portVal, NumberStyles.Integer, CultureInfo.InvariantCulture, out port) || port is < 1 or > 65535)
                    {
                        error = $"Invalid --port value '{portVal}'. Expected integer in range 1..65535.";
                        return false;
                    }
                    break;
                case "--parent-pid":
                    if (!TryReadNextValue(args, ref i, "--parent-pid", out string? pidVal, out error))
                    {
                        return false;
                    }
                    if (!int.TryParse(pidVal, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedPid) || parsedPid <= 0)
                    {
                        error = $"Invalid --parent-pid value '{pidVal}'. Expected positive integer.";
                        return false;
                    }
                    parentPid = parsedPid;
                    break;
                case "--models-dir":
                    if (!TryReadNextValue(args, ref i, "--models-dir", out modelsDir, out error))
                    {
                        return false;
                    }
                    if (string.IsNullOrWhiteSpace(modelsDir))
                    {
                        error = "--models-dir value must not be empty.";
                        return false;
                    }
                    break;
                case "--cache-dir":
                    if (!TryReadNextValue(args, ref i, "--cache-dir", out cacheDir, out error))
                    {
                        return false;
                    }
                    if (string.IsNullOrWhiteSpace(cacheDir))
                    {
                        error = "--cache-dir value must not be empty.";
                        return false;
                    }
                    break;
                case "--wav-out-dir":
                    if (!TryReadNextValue(args, ref i, "--wav-out-dir", out wavOutDir, out error))
                    {
                        return false;
                    }
                    if (string.IsNullOrWhiteSpace(wavOutDir))
                    {
                        error = "--wav-out-dir value must not be empty.";
                        return false;
                    }
                    break;
                default:
                    error = $"Unknown or unexpected argument '{arg}'.";
                    return false;
            }
        }

        int modeCount = (serveFlag ? 1 : 0) + (setupFlag ? 1 : 0) + (selfTestFlag ? 1 : 0);
        if (modeCount > 1)
        {
            error = "Flags --serve, --setup, and --self-test-npu are mutually exclusive.";
            return false;
        }

        CompanionRunMode mode = setupFlag
            ? CompanionRunMode.Setup
            : selfTestFlag
                ? CompanionRunMode.SelfTestNpu
                : CompanionRunMode.Serve;

        options = new CompanionCliOptions(
            mode,
            port,
            parentPid,
            modelsDir,
            cacheDir,
            wavOutDir,
            noAudioDevice,
            showHelp);
        return true;
    }

    private static bool TryReadNextValue(string[] args, ref int index, string flagName, out string? value, out string? error)
    {
        if (index + 1 >= args.Length)
        {
            value = null;
            error = $"Missing value for {flagName}.";
            return false;
        }

        value = args[++index];
        error = null;
        return true;
    }

    private static void PrintUsage(TextWriter writer)
    {
        writer.WriteLine("Usage: KspMissionControl.Companion [--serve] [--port <int>] [--parent-pid <int>] [--models-dir <path>] [--cache-dir <path>] [--wav-out-dir <path>] [--no-audio-device] [--setup] [--self-test-npu]");
    }

    private static async Task<int> RunSetupAsync(string modelsDir, string cacheDir)
    {
        using var cts = new CancellationTokenSource();
        ConsoleCancelEventHandler cancelHandler = (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };
        Console.CancelKeyPress += cancelHandler;

        try
        {
            Console.WriteLine($"[Setup] Ensuring models in '{modelsDir}' (cache: '{cacheDir}')...");
            using var setup = new ModelSetupService(log: Console.WriteLine);
            var progress = new Progress<SetupProgress>(p =>
            {
                if (p.TotalBytes is > 0)
                {
                    double pct = Math.Clamp(100.0 * p.BytesDownloaded / p.TotalBytes.Value, 0.0, 100.0);
                    Console.WriteLine($"[Setup] {p.Stage}: {p.ItemName} ({pct:F1}%) [{p.CompletedItems}/{p.TotalItems}]");
                }
            });

            ModelSetupResult result = await setup.EnsureModelsReadyAsync(modelsDir, cacheDir, progress, cts.Token).ConfigureAwait(false);
            Console.WriteLine($"[Setup] {result.Summary}");
            Console.WriteLine($"[Setup] LLM={result.LlmModelDir} | Espeak={result.EspeakDataDir} | Voices={result.VoiceModelDirs.Count} | DownloadedAny={result.DownloadedAny}");
            return result.Success ? 0 : 1;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[Setup] Failed: {ex.Message}");
            return 1;
        }
        finally
        {
            Console.CancelKeyPress -= cancelHandler;
        }
    }

    private static async Task<int> RunSelfTestNpuAsync(string modelsDir, string cacheDir)
    {
        Console.WriteLine($"[SelfTest] ModelsDir='{modelsDir}', CacheDir='{cacheDir}'");

        using (var setup = new ModelSetupService(log: Console.WriteLine))
        {
            ModelVerificationResult verification = setup.VerifyExisting(modelsDir);
            if (!verification.IsValid)
            {
                string missingPreview = string.Join(", ", verification.MissingFiles.Take(3));
                string corruptPreview = string.Join(", ", verification.CorruptFiles.Take(3));
                Console.Error.WriteLine(
                    $"[SelfTest] Model verification failed (LLM / TTS / espeak-ng-data check). {verification.FailureReason} " +
                    $"Missing=[{missingPreview}] Corrupt=[{corruptPreview}]. Run --setup first.");
                return 1;
            }
        }

        string llmDir = ModelPaths.GetLlmDir(modelsDir);
        using var llm = new NpuLlmEngine(
            new NpuLlmOptions(llmDir, cacheDir, PreferredDevice: "NPU", AllowCpuFallbackOnMissingNpu: false),
            Console.WriteLine);
        using var tts = new TtsEngine(
            new TtsOptions(modelsDir, AttemptNpuProbe: true),
            log: Console.WriteLine);

        if (!await llm.InitializeAsync().ConfigureAwait(false) || !llm.IsReady)
        {
            Console.Error.WriteLine($"[SelfTest] LLM initialization failed on NPU: {llm.InitError}");
            return 1;
        }

        if (!llm.ActiveDevice.Contains("NPU", StringComparison.OrdinalIgnoreCase))
        {
            Console.Error.WriteLine($"[SelfTest] LLM active device '{llm.ActiveDevice}' is not NPU.");
            return 1;
        }

        var sampleTelemetry = new TelemetrySnapshot
        {
            VesselName = "Kerbal X",
            BodyName = "Kerbin",
            Situation = "FLYING",
            AltitudeM = 4500,
            SpeedMps = 280,
            GeeForce = 1.9,
            IsManned = true,
            CrewNames = ["Jebediah Kerman"],
            CommNetState = CommNetState.Green,
            InFlight = true
        };

        LlmChatterResult generated = await llm.GenerateChatterAsync(
            FlightEventType.Launch,
            sampleTelemetry,
            SpeakerRole.KerbalPilot,
            "Jebediah Kerman",
            "Self-test launch callout",
            DisplayLanguage.En).ConfigureAwait(false);

        Console.WriteLine($"[SelfTest] LlmDevice={llm.ActiveDevice} ({llm.DeviceFullName}) | LlmModel={llm.ModelName} | LlmCacheHit={llm.CacheHit}");
        Console.WriteLine($"DE: {generated.TextDe}");
        Console.WriteLine($"EN: {generated.TextEn}");
        Console.WriteLine($"ES: {generated.SpanishText}");

        if (!await tts.InitializeAsync().ConfigureAwait(false) || !tts.IsReady)
        {
            Console.Error.WriteLine($"[SelfTest] TTS initialization failed (Piper / espeak-ng-data): {tts.InitError}");
            return 1;
        }

        TtsSynthesisResult synth = await tts.SynthesizeAsync(
            generated.SpanishText,
            SpeakerRole.MissionControl,
            "CapCom").ConfigureAwait(false);

        if (synth.Samples44100Hz.Length == 0)
        {
            Console.Error.WriteLine("[SelfTest] TTS synthesis returned 0 samples.");
            return 1;
        }

        float[] processed = KerbaleseDsp.ProcessVoice(
            synth.Samples44100Hz,
            synth.SampleRate,
            KerbaleseDspOptions.ForSpeaker(SpeakerRole.MissionControl, "CapCom", CommNetState.Green, seed: 42));

        Console.WriteLine(
            $"[SelfTest] TtsDevice={tts.TtsDevice} | TtsFallbackReason={tts.TtsFallbackReason} | " +
            $"TtsSamples={synth.Samples44100Hz.Length} | DspSamples={processed.Length}");

        return processed.Length > 0 ? 0 : 1;
    }

    private static async Task<int> RunServeAsync(CompanionCliOptions options, string modelsDir, string cacheDir)
    {
        using var shutdownCts = new CancellationTokenSource();
        var shutdownTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        void RequestShutdown(string reason)
        {
            if (!shutdownCts.IsCancellationRequested)
            {
                Console.WriteLine($"[Server] Shutdown requested ({reason}).");
                shutdownCts.Cancel();
            }
            shutdownTcs.TrySetResult();
        }

        ParentWatchdog? watchdog = null;
        if (options.ParentPid.HasValue)
        {
            watchdog = new ParentWatchdog(
                options.ParentPid.Value,
                () => RequestShutdown($"parent PID {options.ParentPid.Value} exited"),
                Console.WriteLine);

            if (!watchdog.ValidateAndStart())
            {
                Console.Error.WriteLine($"[Watchdog] Parent PID {options.ParentPid.Value} is not active; exiting before model load.");
                watchdog.Dispose();
                return 1;
            }
        }

        using (var setup = new ModelSetupService(log: Console.WriteLine))
        {
            ModelVerificationResult verification = setup.VerifyExisting(modelsDir);
            if (!verification.IsValid)
            {
                string missingPreview = string.Join(", ", verification.MissingFiles.Take(3));
                string corruptPreview = string.Join(", ", verification.CorruptFiles.Take(3));
                Console.Error.WriteLine(
                    $"[Serve] Missing or corrupt model / tts / espeak-ng-data files under '{modelsDir}'. {verification.FailureReason} " +
                    $"Missing=[{missingPreview}] Corrupt=[{corruptPreview}]. Run --setup first.");
                watchdog?.Dispose();
                return 1;
            }
        }

        string llmDir = ModelPaths.GetLlmDir(modelsDir);
        NpuLlmEngine? llm = null;
        TtsEngine? tts = null;
        AudioPlaybackService? playback = null;
        ChatterDirector? director = null;
        CompanionServer? server = null;

        ConsoleCancelEventHandler cancelHandler = (_, e) =>
        {
            e.Cancel = true;
            RequestShutdown("Ctrl+C");
        };
        EventHandler processExitHandler = (_, _) => RequestShutdown("ProcessExit");

        Console.CancelKeyPress += cancelHandler;
        AppDomain.CurrentDomain.ProcessExit += processExitHandler;

        try
        {
            llm = new NpuLlmEngine(
                new NpuLlmOptions(llmDir, cacheDir, PreferredDevice: "NPU", AllowCpuFallbackOnMissingNpu: false),
                Console.WriteLine);
            if (!await llm.InitializeAsync(shutdownCts.Token).ConfigureAwait(false) || !llm.IsReady)
            {
                Console.Error.WriteLine($"[Serve] Failed to initialize LLM model on NPU: {llm.InitError}. Run --setup to repair models.");
                return 1;
            }

            tts = new TtsEngine(
                new TtsOptions(modelsDir, AttemptNpuProbe: true),
                log: Console.WriteLine);
            if (!await tts.InitializeAsync(shutdownCts.Token).ConfigureAwait(false) || !tts.IsReady)
            {
                Console.Error.WriteLine($"[Serve] Failed to initialize TTS engine (espeak-ng-data / Piper models): {tts.InitError}. Run --setup to repair models.");
                return 1;
            }

            playback = new AudioPlaybackService(new AudioPlaybackOptions
            {
                NoAudioDevice = options.NoAudioDevice
            });

            director = new ChatterDirector(
                llm,
                tts,
                playback,
                new ChatterDirectorOptions(WavOutDir: options.WavOutDir),
                Console.WriteLine);

            server = new CompanionServer(
                director,
                options.Port,
                () => RequestShutdown("POST /shutdown"),
                Console.WriteLine);

            await server.StartAsync(shutdownCts.Token).ConfigureAwait(false);
            Console.WriteLine($"[Serve] Kerbal Mission Control Companion ready on {server.BaseUrl} (LLM={llm.ActiveDevice}, TTS={tts.TtsDevice}, Audio={playback.ActiveBackendName})");

            await shutdownTcs.Task.ConfigureAwait(false);
            return 0;
        }
        catch (OperationCanceledException) when (shutdownCts.IsCancellationRequested)
        {
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[Serve] Fatal startup/runtime error: {ex.Message}");
            return 1;
        }
        finally
        {
            Console.CancelKeyPress -= cancelHandler;
            AppDomain.CurrentDomain.ProcessExit -= processExitHandler;

            watchdog?.Dispose();

            if (server != null)
            {
                try
                {
                    await server.StopAsync().ConfigureAwait(false);
                    await server.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"[Shutdown] Server stop warning: {ex.Message}");
                }
            }

            if (director != null)
            {
                try
                {
                    await director.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"[Shutdown] Director dispose warning: {ex.Message}");
                }
            }

            if (playback != null)
            {
                try
                {
                    await playback.FlushAndStopAsync().ConfigureAwait(false);
                    await playback.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"[Shutdown] Audio playback dispose warning: {ex.Message}");
                }
            }

            tts?.Dispose();
            llm?.Dispose();
        }
    }
}
