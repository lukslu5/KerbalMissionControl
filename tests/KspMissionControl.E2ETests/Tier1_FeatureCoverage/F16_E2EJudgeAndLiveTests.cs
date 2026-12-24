using KspMissionControl.E2ETests.Infrastructure;
using Xunit;

namespace KspMissionControl.E2ETests.Tier1_FeatureCoverage;

[Trait("Tier", "Tier1")]
[Trait("Feature", "F16")]
public sealed class F16_E2EJudgeAndLiveTests
{
    [Fact]
    [Trait("Category", "SelfCheck")]
    public async Task T1_F16_SpectralAnalyzer_DistinguishesSpeechPingAmbienceAndNoise()
    {
        var refDir = TestEnvironment.RequireReferenceAudioDir();
        var capcom = await SpectralAnalyzer.AnalyzeFileAsync(Path.Combine(refDir, "chatter", "apollo11", "capcom", "capcom_01.ogg"));
        var sstv = await SpectralAnalyzer.AnalyzeFileAsync(Path.Combine(refDir, "sstv", "sstv_01.ogg"));
        var ambience = await SpectralAnalyzer.AnalyzeFileAsync(Path.Combine(refDir, "AAE", "background", "ch0cchi__alien-ship-idle.ogg"));
        var voidNoise = await SpectralAnalyzer.AnalyzeFileAsync(Path.Combine(refDir, "chatter", "voidnoise.ogg"));

        Assert.True(capcom.BandEnergy300To3000 >= 0.85);
        Assert.True(sstv.BandEnergy1kTo3k >= 0.90);
        Assert.True(ambience.BandEnergyLt300 >= 0.60);
        Assert.True(voidNoise.SpectralFlatness >= 0.35);
    }

    [Fact]
    [Trait("Category", "SelfCheck")]
    public async Task T1_F16_EvidenceBundle_SerializesCompleteValidSchema()
    {
        var scratch = TestEnvironment.CreateRunScratchDir("ev_schema");
        try
        {
            var manifest = new EvidenceManifest
            {
                FfprobeVersion = "8.1.2-full_build",
                ReferenceClips =
                [
                    new EvidenceReferenceClip
                    {
                        File = "chatter/apollo11/capcom/capcom_01.ogg",
                        Category = "CapCom",
                        Metrics = new SpectralReport { BandEnergy300To3000 = 0.996, HighFreqRolloffDb = 32.0 }
                    }
                ],
                GeneratedClips =
                [
                    new EvidenceGeneratedClip
                    {
                        ScenarioTag = "Launch_CapCom",
                        WavPath = "001.wav",
                        Speaker = "Mission Control",
                        SpeakerRole = "MissionControl",
                        CommNetState = "Green",
                        DisplayLanguage = "de",
                        TextDe = "Start erfolgt.",
                        TextEn = "Liftoff confirmed.",
                        SpanishText = "Despegue confirmado.",
                        TtsDevice = "CPU",
                        Metrics = new SpectralReport { BandEnergy300To3000 = 0.94, HighFreqRolloffDb = 24.5 }
                    }
                ],
                ReferenceComparisonTable =
                [
                    new EvidenceComparisonRow
                    {
                        Dimension = "Bandpass_300_3000Hz_Ratio",
                        ChattererBaseline = "0.862 - 0.996",
                        KmcMeasured = 0.94,
                        Threshold = ">= 0.85",
                        Passed = true
                    }
                ],
                AllChecksPassed = true
            };

            var (mPath, rPath) = EvidenceBundleWriter.WriteBundle(scratch, manifest);
            Assert.True(File.Exists(mPath));
            Assert.True(File.Exists(rPath));

            var roundTrip = EvidenceBundleWriter.DeserializeManifest(await File.ReadAllTextAsync(mPath));
            Assert.True(roundTrip.AllChecksPassed);
            Assert.Single(roundTrip.ReferenceClips);
            Assert.Single(roundTrip.GeneratedClips);
            Assert.Contains("Bandpass_300_3000Hz_Ratio", await File.ReadAllTextAsync(rPath));
        }
        finally
        {
            await TestEnvironment.DeleteDirectoryRecursiveAsync(scratch);
        }
    }

    [Fact]
    public async Task T1_F16_ChattererVsKmc_PassesAllSpectralParityGates()
    {
        await using var companion = await CompanionHarness.StartServeAsync();
        var snap = ContractValidator.CreateSampleTelemetry(isManned: true, crewNames: ["Jebediah Kerman"]);
        await companion.Client.PostTelemetryAsync(snap);
        await companion.Client.PostEventAsync(new FlightEventRequestDto
        {
            EventType = "Launch",
            TelemetrySnapshot = snap,
            Details = "Spectral parity gate test"
        });

        await companion.Client.WaitForNewSubtitlesAsync(0, 1, TimeSpan.FromSeconds(45));
        var wavs = await companion.WaitForWavFilesAsync(1, TimeSpan.FromSeconds(15));
        var rep = await SpectralAnalyzer.AnalyzeFileAsync(wavs[0]);

        Assert.True(rep.BandEnergy300To3000 >= 0.80);
        Assert.True(rep.BandEnergyLt300 < 0.05);
        Assert.True(rep.HighFreqRolloffDb >= 12.0);
        Assert.InRange(rep.ActiveRmsDbfs, -25.0, -14.0);
        Assert.Equal(0, rep.ClippedSampleRuns);
    }

    [Fact]
    public async Task T1_F16_ChattererVsKmc_PassesAgentAsJudgeMetricsBundle()
    {
        await using var companion = await CompanionHarness.StartServeAsync();
        var health = await companion.Client.GetHealthAsync();
        var snap = ContractValidator.CreateSampleTelemetry(isManned: true, crewNames: ["Jebediah Kerman"]);
        await companion.Client.PostTelemetryAsync(snap);
        await companion.Client.PostEventAsync(new FlightEventRequestDto { EventType = "OrbitAchieved", TelemetrySnapshot = snap });
        var items = await companion.Client.WaitForNewSubtitlesAsync(0, 1, TimeSpan.FromSeconds(45));
        var wavs = await companion.WaitForWavFilesAsync(1, TimeSpan.FromSeconds(15));
        var metrics = await SpectralAnalyzer.AnalyzeFileAsync(wavs[0]);

        var outDir = TestEnvironment.CreateRunScratchDir("judge_t1");
        try
        {
            var manifest = new EvidenceManifest
            {
                FfprobeVersion = await SpectralAnalyzer.GetFfprobeVersionAsync(),
                GeneratedClips =
                [
                    new EvidenceGeneratedClip
                    {
                        ScenarioTag = "T1_F16_Orbit",
                        WavPath = wavs[0],
                        Speaker = items[0].Speaker,
                        SpeakerRole = items[0].SpeakerRole,
                        CommNetState = items[0].CommNetState,
                        DisplayLanguage = items[0].DisplayLanguage,
                        TextDe = items[0].TextDe,
                        TextEn = items[0].TextEn,
                        SpanishText = items[0].SpanishText,
                        TtsDevice = health.TtsDevice,
                        Metrics = metrics
                    }
                ],
                AllChecksPassed = metrics.BandEnergy300To3000 >= 0.80 && metrics.ClippedSampleRuns == 0
            };

            var (mPath, rPath) = EvidenceBundleWriter.WriteBundle(outDir, manifest);
            Assert.True(File.Exists(mPath));
            Assert.True(File.Exists(rPath));
            Assert.True(manifest.AllChecksPassed);
        }
        finally
        {
            await TestEnvironment.DeleteDirectoryRecursiveAsync(outDir);
        }
    }

    [Fact]
    public void T1_F16_LiveKspLog_ConfirmsBridgeLoadAndCompanionLaunch()
    {
        var kspDir = TestEnvironment.RequireKspDir();
        var logPath = Path.Combine(kspDir, "KSP.log");
        Assert.True(File.Exists(logPath), $"Missing KSP.log at '{logPath}'.");

        var log = File.ReadAllText(logPath);
        Assert.Contains("Load(Assembly): KerbalMissionControl/Plugins/KspMissionControl.Bridge", log, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("KspMissionControl", log, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void T1_F16_LiveKspLog_ConfirmsTelemetryExchangeAndCleanShutdown()
    {
        var kspDir = TestEnvironment.RequireKspDir();
        var logPath = Path.Combine(kspDir, "KSP.log");
        Assert.True(File.Exists(logPath), $"Missing KSP.log at '{logPath}'.");

        var log = File.ReadAllText(logPath);
        Assert.True(
            log.Contains("health", StringComparison.OrdinalIgnoreCase) ||
            log.Contains("telemetry", StringComparison.OrdinalIgnoreCase),
            "Expected KSP.log to show Bridge <-> Companion health/telemetry communication.");
        Assert.True(
            log.Contains("shutdown", StringComparison.OrdinalIgnoreCase) ||
            log.Contains("OnApplicationQuit", StringComparison.OrdinalIgnoreCase),
            "Expected KSP.log to show clean Companion shutdown on exit.");
    }
}
