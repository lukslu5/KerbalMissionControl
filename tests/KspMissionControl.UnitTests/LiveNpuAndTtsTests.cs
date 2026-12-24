using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using KspMissionControl.Companion.Audio;
using KspMissionControl.Companion.Inference;
using KspMissionControl.Companion.Setup;
using KspMissionControl.Contracts;
using Xunit;
using Xunit.Abstractions;

namespace KspMissionControl.UnitTests;

[Trait("Category", "LiveNpu")]
public sealed class LiveNpuAndTtsTests
{
    private readonly ITestOutputHelper _output;

    public LiveNpuAndTtsTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact]
    public async Task Live_Setup_NpuLlmCacheHit_PiperTtsProbe_AndFullChatterDirectorPipeline()
    {
        string modelsDir = ModelPaths.ResolveModelsDir();
        string cacheDir = ModelPaths.ResolveCacheDir();
        _output.WriteLine($"Using ModelsDir={modelsDir}, CacheDir={cacheDir}");

        // 1. ModelSetupService real download / verification + idempotency
        using var setupService = new ModelSetupService(log: msg => _output.WriteLine(msg));
        ModelSetupResult setup1 = await setupService.EnsureModelsReadyAsync(modelsDir, cacheDir);
        Assert.True(setup1.Success, setup1.Summary);
        Assert.True(Directory.Exists(setup1.LlmModelDir));
        Assert.True(Directory.Exists(setup1.EspeakDataDir));
        Assert.Equal(4, setup1.VoiceModelDirs.Count);

        ModelSetupResult setup2 = await setupService.EnsureModelsReadyAsync(modelsDir, cacheDir);
        Assert.True(setup2.Success);
        Assert.False(setup2.DownloadedAny);
        Assert.Equal(0, setup2.HttpRequestsMade);

        // 2. Real NPU LLM cold compile -> warm cache hit using isolated temp cacheDir
        string testCacheDir = Path.Combine(Path.GetTempPath(), "kmc_live_npu_cache_" + Guid.NewGuid().ToString("N"));
        string wavDir = Path.Combine(Path.GetTempPath(), "kmc_live_wav_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(testCacheDir);
        Directory.CreateDirectory(wavDir);

        try
        {
            var llmOpts = new NpuLlmOptions(setup1.LlmModelDir, testCacheDir);

            // Cold run
            using (var coldLlm = new NpuLlmEngine(llmOpts, msg => _output.WriteLine(msg)))
            {
                bool coldOk = coldLlm.Initialize();
                Assert.True(coldOk, $"Cold NPU LLM init failed: {coldLlm.InitError}");
                Assert.Equal("NPU", coldLlm.ActiveDevice);
                Assert.Contains("AI Boost", coldLlm.DeviceFullName, StringComparison.OrdinalIgnoreCase);
                Assert.False(coldLlm.CacheHit);

                string[] blobs = Directory.GetFiles(testCacheDir, "*", SearchOption.AllDirectories);
                Assert.NotEmpty(blobs);
                _output.WriteLine($"Cold load produced {blobs.Length} cache file(s) in {coldLlm.LoadTimeMs} ms.");
            }

            // Warm run (cache hit) + real token generation
            using var warmLlm = new NpuLlmEngine(llmOpts, msg => _output.WriteLine(msg));
            bool warmOk = warmLlm.Initialize();
            Assert.True(warmOk, $"Warm NPU LLM init failed: {warmLlm.InitError}");
            Assert.Equal("NPU", warmLlm.ActiveDevice);
            Assert.True(warmLlm.CacheHit, $"Expected CacheHit=true on warm reload from '{testCacheDir}'.");

            var launchSnap = new TelemetrySnapshot
            {
                VesselName = "Kerbal Saturn V",
                BodyName = "Kerbin",
                Situation = "FLYING",
                AltitudeM = 1800,
                SpeedMps = 220,
                GeeForce = 2.4,
                DynamicPressureKpa = 29.0,
                FuelFraction = 0.85,
                IsManned = true,
                CrewNames = ["Jebediah Kerman", "Valentina Kerman"],
                CommNetState = CommNetState.Green,
                InFlight = true
            };

            LlmChatterResult launchLlm = await warmLlm.GenerateChatterAsync(
                FlightEventType.Launch,
                launchSnap,
                SpeakerRole.KerbalPilot,
                "Jebediah Kerman",
                "Liftoff from Kerbal Space Center",
                DisplayLanguage.En);

            _output.WriteLine($"LLM Launch -> DE='{launchLlm.TextDe}' | EN='{launchLlm.TextEn}' | ES='{launchLlm.SpanishText}' | Fallback={launchLlm.UsedFallback}");
            Assert.False(string.IsNullOrWhiteSpace(launchLlm.TextDe));
            Assert.False(string.IsNullOrWhiteSpace(launchLlm.TextEn));
            Assert.False(string.IsNullOrWhiteSpace(launchLlm.SpanishText));
            Assert.NotEqual(launchLlm.TextDe, launchLlm.TextEn);
            Assert.NotEqual(launchLlm.TextEn, launchLlm.SpanishText);

            var reentrySnap = new TelemetrySnapshot
            {
                VesselName = "Kerbal Saturn V",
                BodyName = "Kerbin",
                Situation = "FLYING",
                AltitudeM = 38500,
                SpeedMps = 2150,
                GeeForce = 6.4,
                DynamicPressureKpa = 45.0,
                FuelFraction = 0.12,
                IsManned = true,
                CrewNames = ["Valentina Kerman"],
                CommNetState = CommNetState.Orange,
                InFlight = true
            };

            LlmChatterResult reentryLlm = await warmLlm.GenerateChatterAsync(
                FlightEventType.HardReentry,
                reentrySnap,
                SpeakerRole.MissionControl,
                "CapCom",
                "High-G atmospheric entry",
                DisplayLanguage.De);

            _output.WriteLine($"LLM Reentry -> DE='{reentryLlm.TextDe}' | EN='{reentryLlm.TextEn}' | ES='{reentryLlm.SpanishText}'");
            Assert.NotEqual(launchLlm.TextEn, reentryLlm.TextEn);
            Assert.NotEqual(launchLlm.SpanishText, reentryLlm.SpanishText);

            // 3. Real Piper TTS + OpenVINO NPU probe
            using var tts = new TtsEngine(new TtsOptions(modelsDir), log: msg => _output.WriteLine(msg));
            bool ttsOk = tts.Initialize();
            Assert.True(ttsOk, $"TTS init failed: {tts.InitError}");
            Assert.Equal(4, tts.LoadedVoiceIds.Count);
            Assert.Contains(tts.TtsDevice, new[] { "NPU", "CPU" });
            if (tts.TtsDevice == "CPU")
            {
                Assert.False(string.IsNullOrWhiteSpace(tts.TtsFallbackReason));
                _output.WriteLine($"TTS Fallback Reason: {tts.TtsFallbackReason}");
            }

            TtsSynthesisResult capSynth = await tts.SynthesizeAsync(reentryLlm.SpanishText, SpeakerRole.MissionControl, "CapCom");
            TtsSynthesisResult jebSynth = await tts.SynthesizeAsync(launchLlm.SpanishText, SpeakerRole.KerbalPilot, "Jebediah Kerman");
            TtsSynthesisResult valSynth = await tts.SynthesizeAsync(launchLlm.SpanishText, SpeakerRole.KerbalPilot, "Valentina Kerman");

            Assert.Equal(KerbaleseDsp.SampleRate, capSynth.SampleRate);
            Assert.True(capSynth.Samples44100Hz.Length >= KerbaleseDsp.SampleRate, "CapCom TTS < 1.0s");
            Assert.True(jebSynth.Samples44100Hz.Length >= KerbaleseDsp.SampleRate, "Jeb TTS < 1.0s");
            Assert.True(valSynth.Samples44100Hz.Length >= KerbaleseDsp.SampleRate, "Val TTS < 1.0s");
            Assert.NotEqual(jebSynth.VoiceId, valSynth.VoiceId);
            Assert.NotEqual(capSynth.VoiceId, jebSynth.VoiceId);

            // 4. Full ChatterDirector live pipeline + WAV verification
            using var playback = new AudioPlaybackService(new AudioPlaybackOptions { NoAudioDevice = true });
            await using var director = new ChatterDirector(
                warmLlm,
                tts,
                playback,
                new ChatterDirectorOptions(WavOutDir: wavDir, EnablePeriodicScheduler: false),
                msg => _output.WriteLine(msg));

            SubtitleItem? sub = await director.ProcessEventNowAsync(new FlightEventRequest
            {
                EventType = FlightEventType.OrbitAchieved,
                TelemetrySnapshot = launchSnap,
                Details = "Circularized orbit at 80 km"
            });

            Assert.NotNull(sub);
            Assert.True(sub!.DurationSec >= 1.0, $"Expected >= 1.0s WAV, got {sub.DurationSec:F2}s");
            Assert.Equal(SpeakerRole.KerbalPilot, sub.SpeakerRole);

            string[] wavs = Directory.GetFiles(wavDir, "*.wav");
            Assert.Single(wavs);
            WavData wav = WavWriter.ReadFromFile(wavs[0]);
            Assert.Equal(KerbaleseDsp.SampleRate, wav.SampleRate);
            Assert.Contains(wav.Samples, s => Math.Abs(s) > 0.01f);
            Assert.All(wav.Samples, s => Assert.InRange(s, -0.98f, 0.98f));

            HealthStatus health = director.GetHealthStatus();
            Assert.True(health.Ready);
            Assert.Equal("NPU", health.LlmDevice);
            Assert.True(health.LlmCacheHit);
            Assert.Equal(1, health.TotalTransmissions);
        }
        finally
        {
            try { if (Directory.Exists(testCacheDir)) Directory.Delete(testCacheDir, recursive: true); } catch { }
            try { if (Directory.Exists(wavDir)) Directory.Delete(wavDir, recursive: true); } catch { }
        }
    }
}
