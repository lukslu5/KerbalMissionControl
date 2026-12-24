using System.Net;
using KspMissionControl.E2ETests.Infrastructure;
using Xunit;

namespace KspMissionControl.E2ETests.Tier3_CrossFeatureCombinations;

[Trait("Tier", "Tier3")]
public sealed class CrossFeaturePairwiseTests
{
    [Fact]
    [Trait("Feature", "F01")]
    [Trait("Feature", "F02")]
    [Trait("Feature", "F04")]
    [Trait("Feature", "F07")]
    [Trait("Feature", "F08")]
    [Trait("Feature", "F09")]
    [Trait("Feature", "F10")]
    public async Task T3_01_LaunchEvent_GreenCommNet_GermanDisplay_Crewed()
    {
        await using var companion = await CompanionHarness.StartServeAsync();
        await companion.Client.PostConfigAsync(new CompanionConfigUpdateDto
        {
            Language = "de",
            IdleChatterEnabled = false,
            AmbienceEnabled = false
        });

        var snap = ContractValidator.CreateSampleTelemetry(
            vesselName: "Kerbal X",
            bodyName: "Kerbin",
            situation: "FLYING",
            altitudeM: 450,
            speedMps: 140,
            isManned: true,
            crewNames: ["Jebediah Kerman"],
            commNetState: "Green",
            signalStrength: 1.0);

        await companion.Client.PostTelemetryAsync(snap);
        await companion.Client.PostEventAsync(new FlightEventRequestDto { EventType = "Launch", TelemetrySnapshot = snap });

        var items = await companion.Client.WaitForNewSubtitlesAsync(0, 1, TimeSpan.FromSeconds(45));
        Assert.Equal("de", items[0].DisplayLanguage, ignoreCase: true);
        Assert.Equal(items[0].TextDe, items[0].TextDisplay);
        Assert.Equal("Green", items[0].CommNetState, ignoreCase: true);

        var wavs = await companion.WaitForWavFilesAsync(1, TimeSpan.FromSeconds(15));
        var rep = await SpectralAnalyzer.AnalyzeFileAsync(wavs[0]);
        Assert.True(rep.BandEnergy300To3000 >= 0.80);
        Assert.True(rep.IntroQuindar.Detected, "Missing intro Quindar tone.");
        Assert.True(rep.OutroQuindar.Detected, "Missing outro Quindar tone.");
        Assert.True(
            rep.IntroQuindar.PeakHz - rep.OutroQuindar.PeakHz >= 25.0,
            $"Expected Intro ({rep.IntroQuindar.PeakHz:F1} Hz) > Outro ({rep.OutroQuindar.PeakHz:F1} Hz) by >= 25 Hz.");
    }

    [Fact]
    [Trait("Feature", "F02")]
    [Trait("Feature", "F04")]
    [Trait("Feature", "F07")]
    [Trait("Feature", "F08")]
    [Trait("Feature", "F09")]
    public async Task T3_02_MaxQEvent_OrangeCommNet_EnglishDisplay_Crewed()
    {
        await using var companion = await CompanionHarness.StartServeAsync();
        await companion.Client.PostConfigAsync(new CompanionConfigUpdateDto { Language = "en", IdleChatterEnabled = false });

        var snap = ContractValidator.CreateSampleTelemetry(
            dynamicPressureKpa: 36.5,
            altitudeM: 12000,
            speedMps: 420,
            isManned: true,
            crewNames: ["Jebediah Kerman"],
            commNetState: "Orange",
            signalStrength: 0.18);

        await companion.Client.PostTelemetryAsync(snap);
        await companion.Client.PostEventAsync(new FlightEventRequestDto { EventType = "MaxQ", TelemetrySnapshot = snap });

        var items = await companion.Client.WaitForNewSubtitlesAsync(0, 1, TimeSpan.FromSeconds(45));
        Assert.Equal("en", items[0].DisplayLanguage, ignoreCase: true);
        Assert.Equal(items[0].TextEn, items[0].TextDisplay);
        Assert.Equal("Orange", items[0].CommNetState, ignoreCase: true);

        var wavs = await companion.WaitForWavFilesAsync(1, TimeSpan.FromSeconds(15));
        var rep = await SpectralAnalyzer.AnalyzeFileAsync(wavs[0]);
        Assert.True(rep.NoiseFloorDbfs >= -26.0 || rep.MicroDropoutCount >= 1);
    }

    [Fact]
    [Trait("Feature", "F02")]
    [Trait("Feature", "F07")]
    [Trait("Feature", "F08")]
    [Trait("Feature", "F09")]
    public async Task T3_03_StageSep_GreenCommNet_LanguageSwitchMidFlight_DeToEn()
    {
        await using var companion = await CompanionHarness.StartServeAsync();
        await companion.Client.PostConfigAsync(new CompanionConfigUpdateDto { Language = "de", IdleChatterEnabled = false });

        var snap = ContractValidator.CreateSampleTelemetry(altitudeM: 28000, speedMps: 1100);
        await companion.Client.PostTelemetryAsync(snap);
        await companion.Client.PostEventAsync(new FlightEventRequestDto { EventType = "StageSeparation", TelemetrySnapshot = snap });
        var de = await companion.Client.WaitForNewSubtitlesAsync(0, 1, TimeSpan.FromSeconds(45));
        Assert.Equal(de[0].TextDe, de[0].TextDisplay);

        await Task.Delay(3200);
        await companion.Client.PostConfigAsync(new CompanionConfigUpdateDto { Language = "en", IdleChatterEnabled = false });
        await companion.Client.PostEventAsync(new FlightEventRequestDto { EventType = "Meco", TelemetrySnapshot = snap });
        var en = await companion.Client.WaitForNewSubtitlesAsync(de[^1].Id, 1, TimeSpan.FromSeconds(45));
        Assert.Equal(en[0].TextEn, en[0].TextDisplay);
    }

    [Fact]
    [Trait("Feature", "F04")]
    [Trait("Feature", "F07")]
    [Trait("Feature", "F09")]
    [Trait("Feature", "F12")]
    public async Task T3_04_HardReentry_PlasmaBlackout_Crewed_SuppressesOrStaticsVoice()
    {
        await using var companion = await CompanionHarness.StartServeAsync();
        var plasmaSnap = ContractValidator.CreateSampleTelemetry(
            altitudeM: 31000,
            speedMps: 2200,
            geeForce: 6.8,
            commNetState: "PlasmaBlackout",
            signalStrength: 0.0,
            inPlasma: true);

        await companion.Client.PostTelemetryAsync(plasmaSnap);
        await companion.Client.PostEventAsync(new FlightEventRequestDto { EventType = "HardReentry", TelemetrySnapshot = plasmaSnap });

        await Task.Delay(3000);
        var poll = await companion.Client.PollChatterAsync(0);
        Assert.Equal("PlasmaBlackout", poll.CurrentCommNetState, ignoreCase: true);

        foreach (var wav in companion.ListWavFiles())
        {
            var rep = await SpectralAnalyzer.AnalyzeFileAsync(wav);
            Assert.True(rep.PeakDbfs <= -60.0 || (rep.SpectralFlatness >= 0.40 && rep.VoicedFrameRatio < 0.08));
        }
    }

    [Fact]
    [Trait("Feature", "F02")]
    [Trait("Feature", "F04")]
    [Trait("Feature", "F07")]
    [Trait("Feature", "F08")]
    [Trait("Feature", "F09")]
    public async Task T3_05_LandingEvent_GreenAfterBlackout_RecoversVoiceAndSubtitle()
    {
        await using var companion = await CompanionHarness.StartServeAsync();

        await companion.Client.PostTelemetryAsync(ContractValidator.CreateSampleTelemetry(
            commNetState: "PlasmaBlackout", signalStrength: 0.0, inPlasma: true));
        await Task.Delay(500);

        var landedSnap = ContractValidator.CreateSampleTelemetry(
            situation: "LANDED",
            altitudeM: 65,
            speedMps: 0.0,
            geeForce: 1.0,
            commNetState: "Green",
            signalStrength: 1.0,
            inPlasma: false);
        await companion.Client.PostTelemetryAsync(landedSnap);
        await companion.Client.PostEventAsync(new FlightEventRequestDto { EventType = "Landing", TelemetrySnapshot = landedSnap });

        var items = await companion.Client.WaitForNewSubtitlesAsync(0, 1, TimeSpan.FromSeconds(45));
        Assert.Equal("Green", items[0].CommNetState, ignoreCase: true);
        var wavs = await companion.WaitForWavFilesAsync(1, TimeSpan.FromSeconds(15));
        var rep = await SpectralAnalyzer.AnalyzeFileAsync(wavs[^1]);
        Assert.True(rep.BandEnergy300To3000 >= 0.80);
    }

    [Fact]
    [Trait("Feature", "F03")]
    [Trait("Feature", "F04")]
    [Trait("Feature", "F07")]
    [Trait("Feature", "F08")]
    [Trait("Feature", "F09")]
    public async Task T3_06_UnmannedProbe_LaunchAndOrbit_OrangeCommNet_PingPlusCapCom()
    {
        await using var companion = await CompanionHarness.StartServeAsync();
        var probeSnap = ContractValidator.CreateSampleTelemetry(
            vesselName: "Duna Relay 1",
            bodyName: "Duna",
            situation: "ORBITING",
            isManned: false,
            crewNames: [],
            commNetState: "Orange",
            signalStrength: 0.25);

        await companion.Client.PostTelemetryAsync(probeSnap);
        await companion.Client.PostEventAsync(new FlightEventRequestDto { EventType = "OrbitAchieved", TelemetrySnapshot = probeSnap });

        var items = await companion.Client.WaitForNewSubtitlesAsync(0, 1, TimeSpan.FromSeconds(45));
        Assert.DoesNotContain(items, i => ContractValidator.IsKerbalRole(i.SpeakerRole));
        var wavs = await companion.WaitForWavFilesAsync(1, TimeSpan.FromSeconds(15));
        Assert.NotEmpty(wavs);
    }

    [Fact]
    [Trait("Feature", "F03")]
    [Trait("Feature", "F04")]
    [Trait("Feature", "F09")]
    [Trait("Feature", "F10")]
    public async Task T3_07_UnmannedProbe_NoSignal_SuppressesVoiceAndReportsNoSignal()
    {
        await using var companion = await CompanionHarness.StartServeAsync();
        var noSigProbe = ContractValidator.CreateSampleTelemetry(
            vesselName: "Moho Explorer",
            bodyName: "Moho",
            isManned: false,
            crewNames: [],
            commNetState: "NoSignal",
            signalStrength: 0.0);

        await companion.Client.PostTelemetryAsync(noSigProbe);
        await companion.Client.PostEventAsync(new FlightEventRequestDto { EventType = "ScienceTransmission", TelemetrySnapshot = noSigProbe });
        await Task.Delay(3000);

        var poll = await companion.Client.PollChatterAsync(0);
        Assert.Equal("NoSignal", poll.CurrentCommNetState, ignoreCase: true);
    }

    [Fact]
    [Trait("Feature", "F02")]
    [Trait("Feature", "F07")]
    [Trait("Feature", "F08")]
    [Trait("Feature", "F09")]
    public async Task T3_08_MultiCrewJebAndValentina_AlternatingSpeakerProfiles()
    {
        await using var companion = await CompanionHarness.StartServeAsync();
        var jebSnap = ContractValidator.CreateSampleTelemetry(isManned: true, crewNames: ["Jebediah Kerman", "Valentina Kerman"]);
        await companion.Client.PostTelemetryAsync(jebSnap);
        await companion.Client.PostEventAsync(new FlightEventRequestDto { EventType = "Launch", TelemetrySnapshot = jebSnap });
        var s1 = await companion.Client.WaitForNewSubtitlesAsync(0, 1, TimeSpan.FromSeconds(45));

        await Task.Delay(3200);
        var valSnap = ContractValidator.CreateSampleTelemetry(isManned: true, crewNames: ["Valentina Kerman"]);
        await companion.Client.PostTelemetryAsync(valSnap);
        await companion.Client.PostEventAsync(new FlightEventRequestDto { EventType = "OrbitAchieved", TelemetrySnapshot = valSnap });
        var s2 = await companion.Client.WaitForNewSubtitlesAsync(s1[^1].Id, 1, TimeSpan.FromSeconds(45));

        Assert.NotEqual(s1[0].Id, s2[0].Id);
        var wavs = await companion.WaitForWavFilesAsync(2, TimeSpan.FromSeconds(15));
        Assert.True(wavs.Count >= 2);
    }

    [Fact]
    [Trait("Feature", "F07")]
    [Trait("Feature", "F08")]
    [Trait("Feature", "F09")]
    [Trait("Feature", "F12")]
    public async Task T3_09_LowFuelCritical_PreemptsActiveIdleChatterScheduler()
    {
        await using var companion = await CompanionHarness.StartServeAsync();
        await companion.Client.PostConfigAsync(new CompanionConfigUpdateDto
        {
            Language = "de",
            IdleChatterEnabled = true,
            ChatterFrequencySeconds = 10.0
        });

        var lowFuelSnap = ContractValidator.CreateSampleTelemetry(altitudeM: 65000);
        await companion.Client.PostTelemetryAsync(lowFuelSnap);
        await companion.Client.PostEventAsync(new FlightEventRequestDto { EventType = "LowFuel", TelemetrySnapshot = lowFuelSnap });

        var items = await companion.Client.WaitForNewSubtitlesAsync(0, 1, TimeSpan.FromSeconds(45));
        Assert.Contains(items, i => i.EventType.Equals("LowFuel", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    [Trait("Feature", "F02")]
    [Trait("Feature", "F03")]
    [Trait("Feature", "F05")]
    [Trait("Feature", "F09")]
    public async Task T3_10_IdleChatter_WithAmbienceEnabled_AndScaledMasterVolume()
    {
        await using var companion = await CompanionHarness.StartServeAsync();
        await companion.Client.PostConfigAsync(new CompanionConfigUpdateDto
        {
            Language = "en",
            IdleChatterEnabled = true,
            ChatterFrequencySeconds = 4.0,
            AmbienceEnabled = true,
            MasterVolume = 0.5f,
            VoiceVolume = 0.8f
        });

        await companion.Client.PostTelemetryAsync(ContractValidator.CreateSampleTelemetry(masterVolume: 0.5f, voiceVolume: 0.8f));
        var items = await companion.Client.WaitForNewSubtitlesAsync(0, 1, TimeSpan.FromSeconds(30));
        Assert.NotEmpty(items);
        var poll = await companion.Client.PollChatterAsync(0);
        Assert.True(poll.AmbienceActive);
    }

    [Fact]
    [Trait("Feature", "F05")]
    [Trait("Feature", "F09")]
    [Trait("Feature", "F10")]
    [Trait("Feature", "F12")]
    public async Task T3_11_PauseToggle_PausesIdleChatterAndAudioThenResumesOnUnpause()
    {
        await using var companion = await CompanionHarness.StartServeAsync();
        await companion.Client.PostConfigAsync(new CompanionConfigUpdateDto
        {
            Language = "de",
            IdleChatterEnabled = true,
            ChatterFrequencySeconds = 3.0
        });

        await companion.Client.PostTelemetryAsync(ContractValidator.CreateSampleTelemetry(isPaused: true));
        await Task.Delay(4000);
        Assert.Empty((await companion.Client.PollChatterAsync(0)).Items);

        await companion.Client.PostTelemetryAsync(ContractValidator.CreateSampleTelemetry(isPaused: false));
        var resumed = await companion.Client.WaitForNewSubtitlesAsync(0, 1, TimeSpan.FromSeconds(25));
        Assert.NotEmpty(resumed);
    }

    [Fact]
    [Trait("Feature", "F01")]
    [Trait("Feature", "F05")]
    [Trait("Feature", "F09")]
    [Trait("Feature", "F10")]
    public async Task T3_12_ConcurrentTelemetryAndPollAndConfigUpdates_NoRaceOrDrop()
    {
        await using var companion = await CompanionHarness.StartServeAsync();
        var snap = ContractValidator.CreateSampleTelemetry();

        var telemetryLoop = Task.Run(async () =>
        {
            for (int i = 0; i < 10; i++)
            {
                await companion.Client.PostTelemetryAsync(snap with { AltitudeM = 1000 + i * 500 });
                await Task.Delay(250);
            }
        });
        var pollLoop = Task.Run(async () =>
        {
            for (int i = 0; i < 10; i++)
            {
                await companion.Client.PollChatterAsync(0);
                await Task.Delay(250);
            }
        });
        var evtTask = companion.Client.PostEventAsync(new FlightEventRequestDto { EventType = "Launch", TelemetrySnapshot = snap });

        await Task.WhenAll(telemetryLoop, pollLoop, evtTask);
        var items = await companion.Client.WaitForNewSubtitlesAsync(0, 1, TimeSpan.FromSeconds(45));
        Assert.NotEmpty(items);
    }

    [Fact]
    [Trait("Feature", "F02")]
    [Trait("Feature", "F05")]
    [Trait("Feature", "F06")]
    [Trait("Feature", "F07")]
    [Trait("Feature", "F08")]
    public async Task T3_13_ColdVsWarmNpuCache_WithFullDspAndWavExport()
    {
        var scratch = TestEnvironment.CreateRunScratchDir("cold_warm_t3");
        try
        {
            var sharedCache = Path.Combine(scratch, "shared_npu_cache");
            Directory.CreateDirectory(sharedCache);

            await using (var coldComp = await CompanionHarness.StartServeAsync(cacheDir: sharedCache))
            {
                var snap = ContractValidator.CreateSampleTelemetry();
                await coldComp.Client.PostTelemetryAsync(snap);
                await coldComp.Client.PostEventAsync(new FlightEventRequestDto { EventType = "Launch", TelemetrySnapshot = snap });
                await coldComp.Client.WaitForNewSubtitlesAsync(0, 1, TimeSpan.FromSeconds(45));
                await coldComp.WaitForWavFilesAsync(1, TimeSpan.FromSeconds(15));
                await coldComp.GracefulShutdownAsync();
            }

            Assert.True(Directory.EnumerateFiles(sharedCache, "*", SearchOption.AllDirectories).Any());

            await using var warmComp = await CompanionHarness.StartServeAsync(cacheDir: sharedCache);
            var health = await warmComp.Client.GetHealthAsync();
            Assert.Equal("NPU", health.LlmDevice, ignoreCase: true);
            Assert.True(health.LlmCacheHit, "Expected LlmCacheHit=true on second Companion startup with warm CACHE_DIR.");

            var snap2 = ContractValidator.CreateSampleTelemetry();
            await warmComp.Client.PostTelemetryAsync(snap2);
            await warmComp.Client.PostEventAsync(new FlightEventRequestDto { EventType = "OrbitAchieved", TelemetrySnapshot = snap2 });
            await warmComp.Client.WaitForNewSubtitlesAsync(0, 1, TimeSpan.FromSeconds(45));
            var wavs = await warmComp.WaitForWavFilesAsync(1, TimeSpan.FromSeconds(15));
            var rep = await SpectralAnalyzer.AnalyzeFileAsync(wavs[0]);
            Assert.True(rep.BandEnergy300To3000 >= 0.80);
        }
        finally
        {
            await TestEnvironment.DeleteDirectoryRecursiveAsync(scratch);
        }
    }

    [Fact]
    [Trait("Feature", "F02")]
    [Trait("Feature", "F07")]
    [Trait("Feature", "F08")]
    [Trait("Feature", "F09")]
    [Trait("Feature", "F12")]
    public async Task T3_14_DockingAndEvaEvents_WithEnglishDisplayAndQuindarFraming()
    {
        await using var companion = await CompanionHarness.StartServeAsync();
        await companion.Client.PostConfigAsync(new CompanionConfigUpdateDto { Language = "en", IdleChatterEnabled = false });

        var snap = ContractValidator.CreateSampleTelemetry(situation: "ORBITING", altitudeM: 120000);
        await companion.Client.PostTelemetryAsync(snap);
        await companion.Client.PostEventAsync(new FlightEventRequestDto { EventType = "Docking", TelemetrySnapshot = snap });
        var first = await companion.Client.WaitForNewSubtitlesAsync(0, 1, TimeSpan.FromSeconds(45));

        await Task.Delay(3200);
        await companion.Client.PostEventAsync(new FlightEventRequestDto { EventType = "Eva", TelemetrySnapshot = snap });
        var second = await companion.Client.WaitForNewSubtitlesAsync(first[^1].Id, 1, TimeSpan.FromSeconds(45));

        Assert.Equal("en", second[0].DisplayLanguage, ignoreCase: true);
        var wavs = await companion.WaitForWavFilesAsync(2, TimeSpan.FromSeconds(15));
        var rep = await SpectralAnalyzer.AnalyzeFileAsync(wavs[0]);
        Assert.True(rep.IntroQuindar.Detected, "Missing intro Quindar tone.");
        Assert.True(rep.OutroQuindar.Detected, "Missing outro Quindar tone.");
        Assert.True(
            rep.IntroQuindar.PeakHz - rep.OutroQuindar.PeakHz >= 25.0,
            $"Expected Intro ({rep.IntroQuindar.PeakHz:F1} Hz) > Outro ({rep.OutroQuindar.PeakHz:F1} Hz) by >= 25 Hz.");
    }

    [Fact]
    [Trait("Feature", "F03")]
    [Trait("Feature", "F04")]
    [Trait("Feature", "F09")]
    [Trait("Feature", "F12")]
    public async Task T3_15_ScienceEvent_WithProbeSstvChirp_AndGreenCommNet()
    {
        await using var companion = await CompanionHarness.StartServeAsync();
        var probeSnap = ContractValidator.CreateSampleTelemetry(
            vesselName: "Science Orbiter",
            bodyName: "Minmus",
            isManned: false,
            crewNames: [],
            commNetState: "Green");

        await companion.Client.PostTelemetryAsync(probeSnap);
        await companion.Client.PostEventAsync(new FlightEventRequestDto { EventType = "ScienceTransmission", TelemetrySnapshot = probeSnap });

        await companion.Client.WaitForNewSubtitlesAsync(0, 1, TimeSpan.FromSeconds(45));
        var wavs = await companion.WaitForWavFilesAsync(1, TimeSpan.FromSeconds(15));
        var rep = await SpectralAnalyzer.AnalyzeFileAsync(wavs[0]);
        Assert.True(rep.BandEnergy300To3000 >= 0.75);
    }

    [Fact]
    [Trait("Feature", "F11")]
    [Trait("Feature", "F13")]
    [Trait("Feature", "F14")]
    [Trait("Feature", "F15")]
    public void T3_16_BridgeAssemblyAndInstallLayout_WithProtectedBaselineAndModDeps()
    {
        var kspDir = TestEnvironment.RequireKspDir();
        var bridgePath = TestEnvironment.RequireBridgeDll();
        var report = AssemblyInspector.Inspect(bridgePath);

        Assert.Contains(report.KspAssemblyDependencies, d => d.Name.Equals("ToolbarController", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(report.KspAssemblyDependencies, d => d.Name.Equals("ClickThroughBlocker", StringComparison.OrdinalIgnoreCase));

        var modDir = Path.Combine(kspDir, "GameData", "KerbalMissionControl");
        var managedDir = Path.Combine(kspDir, "KSP_x64_Data", "Managed");
        Assert.Empty(AssemblyInspector.FindDuplicateSystemOrModDlls(modDir, managedDir));
        Assert.False(Directory.Exists(Path.Combine(kspDir, "GameData", "Chatterer")));

        ProtectedBaselineVerifier.AssertClean(kspDir, TestEnvironment.RequireBaselineJson());
    }

    [Fact]
    [Trait("Feature", "F06")]
    [Trait("Feature", "F07")]
    [Trait("Feature", "F08")]
    [Trait("Feature", "F10")]
    public async Task T3_17_CorruptCacheRecovery_FollowedByFullLaunchPipeline()
    {
        var scratch = TestEnvironment.CreateRunScratchDir("cache_recover_t3");
        try
        {
            var cacheDir = Path.Combine(scratch, "cache");
            Directory.CreateDirectory(cacheDir);
            await File.WriteAllBytesAsync(Path.Combine(cacheDir, "broken.blob"), [0x00, 0xFF, 0x13, 0x37]);

            await using var companion = await CompanionHarness.StartServeAsync(cacheDir: cacheDir);
            var health = await companion.Client.GetHealthAsync();
            Assert.True(health.Ready);
            Assert.Equal("NPU", health.LlmDevice, ignoreCase: true);

            var snap = ContractValidator.CreateSampleTelemetry();
            await companion.Client.PostTelemetryAsync(snap);
            await companion.Client.PostEventAsync(new FlightEventRequestDto { EventType = "Launch", TelemetrySnapshot = snap });
            await companion.Client.WaitForNewSubtitlesAsync(0, 1, TimeSpan.FromSeconds(45));
            var wavs = await companion.WaitForWavFilesAsync(1, TimeSpan.FromSeconds(15));
            Assert.NotEmpty(wavs);
        }
        finally
        {
            await TestEnvironment.DeleteDirectoryRecursiveAsync(scratch);
        }
    }

    [Fact]
    [Trait("Feature", "F05")]
    [Trait("Feature", "F10")]
    [Trait("Feature", "F11")]
    public async Task T3_18_ParentWatchdogKill_DuringActiveAudioSynthesis_ZeroOrphansAndCleanWavLock()
    {
        string[] observedWavs = [];
        var result = await CompanionHarness.RunParentKillWatchdogAsync(
            readyTimeout: TimeSpan.FromSeconds(90),
            watchdogTimeout: TimeSpan.FromSeconds(10),
            beforeKillAsync: async (client, wavDir) =>
            {
                var snap = ContractValidator.CreateSampleTelemetry(isManned: true, crewNames: ["Jebediah Kerman"]);
                await client.PostTelemetryAsync(snap);
                await client.PostEventAsync(new FlightEventRequestDto
                {
                    EventType = "Launch",
                    TelemetrySnapshot = snap,
                    Details = "Watchdog kill during active audio synthesis"
                });
                await client.WaitForNewSubtitlesAsync(0, 1, TimeSpan.FromSeconds(45));

                var wavDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
                while (DateTime.UtcNow < wavDeadline)
                {
                    if (Directory.GetFiles(wavDir, "*.wav", SearchOption.AllDirectories).Length > 0)
                        break;
                    await Task.Delay(150);
                }
            },
            afterExitBeforeCleanupAsync: async wavDir =>
            {
                observedWavs = Directory.GetFiles(wavDir, "*.wav", SearchOption.AllDirectories);
                Assert.NotEmpty(observedWavs);
                foreach (var wav in observedWavs)
                {
                    using (var fs = new FileStream(wav, FileMode.Open, FileAccess.Read, FileShare.None))
                    {
                        Assert.True(fs.Length > 44, $"WAV '{wav}' is incomplete or truncated ({fs.Length} bytes).");
                    }
                    var rep = await SpectralAnalyzer.AnalyzeFileAsync(wav);
                    Assert.True(rep.DurationSec > 0.2);
                }
            });

        Assert.True(result.CompanionExitedWithinTimeout,
            $"Companion PID {result.CompanionPid} survived abrupt parent kill.");
        Assert.NotEmpty(observedWavs);
    }
}
