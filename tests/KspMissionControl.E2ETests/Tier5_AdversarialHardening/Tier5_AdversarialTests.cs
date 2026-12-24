using KspMissionControl.E2ETests.Infrastructure;
using Xunit;

namespace KspMissionControl.E2ETests.Tier5_AdversarialHardening;

[Trait("Tier", "Tier5")]
[Trait("Feature", "F16")]
public sealed class Tier5_AdversarialTests
{
    [Fact]
    [Trait("Feature", "F09")]
    public async Task T5_01_PausedManualTest_EmitsSubtitleImmediatelyWithoutBlockingCrash()
    {
        await using var companion = await CompanionHarness.StartServeAsync();
        await companion.Client.PostConfigAsync(new CompanionConfigUpdateDto
        {
            Language = "de",
            IdleChatterEnabled = false,
            AmbienceEnabled = false,
            MasterVolume = 1.0f,
            VoiceVolume = 1.0f
        });

        var pausedSnap = ContractValidator.CreateSampleTelemetry(
            isManned: true,
            crewNames: ["Jebediah Kerman"],
            commNetState: "Green",
            isPaused: true,
            inFlight: true);
        await companion.Client.PostTelemetryAsync(pausedSnap);

        await companion.Client.PostEventAsync(new FlightEventRequestDto
        {
            EventType = "ManualTest",
            TelemetrySnapshot = pausedSnap,
            Details = "Paused radio test"
        });

        var manualSubs = await companion.Client.WaitForNewSubtitlesAsync(0, 1, TimeSpan.FromSeconds(10));
        Assert.Single(manualSubs);
        Assert.Equal("ManualTest", manualSubs[0].EventType, ignoreCase: true);

        await companion.Client.PostEventAsync(new FlightEventRequestDto
        {
            EventType = "Crash",
            TelemetrySnapshot = pausedSnap,
            Details = "High-priority event while still paused"
        });

        var crashSubs = await companion.Client.WaitForNewSubtitlesAsync(manualSubs[^1].Id, 1, TimeSpan.FromSeconds(10));
        Assert.Single(crashSubs);
        Assert.Equal("Crash", crashSubs[0].EventType, ignoreCase: true);

        // Unpause and verify clean shutdown
        await companion.Client.PostTelemetryAsync(pausedSnap with { IsPaused = false });
        await Task.Delay(300);
        int exitCode = await companion.GracefulShutdownAsync();
        Assert.Equal(0, exitCode);
    }

    [Fact]
    [Trait("Feature", "F03")]
    public async Task T5_02_LiveAmbience_DominatedBySub300Hz_AndStopsOnPauseAndNoSignal()
    {
        await using var companion = await CompanionHarness.StartServeAsync();
        await companion.Client.PostConfigAsync(new CompanionConfigUpdateDto
        {
            Language = "en",
            IdleChatterEnabled = false,
            ChatterFrequencySeconds = 120.0,
            AmbienceEnabled = true,
            MasterVolume = 1.0f,
            VoiceVolume = 0.0f
        });

        var activeSnap = ContractValidator.CreateSampleTelemetry(
            isManned: true,
            crewNames: ["Jebediah Kerman"],
            commNetState: "Green",
            masterVolume: 1.0f,
            voiceVolume: 0.0f,
            isPaused: false,
            inFlight: true);
        await companion.Client.PostTelemetryAsync(activeSnap);

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        HealthStatusDto? health = null;
        while (DateTime.UtcNow < deadline)
        {
            health = await companion.Client.GetHealthAsync();
            if (health.AmbiencePlaying && health.AmbienceFramesGenerated > 0)
                break;
            await Task.Delay(150);
        }

        Assert.NotNull(health);
        Assert.True(health!.AmbiencePlaying, "Expected AmbiencePlaying=true when AmbienceEnabled=true & InFlight=true & Green.");
        Assert.True(health.AmbienceFramesGenerated > 0, $"Expected AmbienceFramesGenerated > 0, got {health.AmbienceFramesGenerated}.");

        var ambienceWav = await companion.WaitForAmbienceWavAsync(TimeSpan.FromSeconds(5));
        var report = await SpectralAnalyzer.AnalyzeFileAsync(ambienceWav);
        Assert.True(report.BandEnergyLt300 >= 0.55, $"Expected <300 Hz dominance >= 55%, got {report.BandEnergyLt300:P1}");
        Assert.True(report.SpectralCentroidHz < 300.0, $"Expected centroid < 300 Hz, got {report.SpectralCentroidHz:F1} Hz");

        // Verify zero numbered event WAVs were emitted
        Assert.Empty(companion.ListWavFiles());

        // Paused -> ambience must stop immediately
        await companion.Client.PostTelemetryAsync(activeSnap with { IsPaused = true });
        var pausedHealth = await companion.Client.GetHealthAsync();
        var pausedPoll = await companion.Client.PollChatterAsync(0);
        Assert.False(pausedHealth.AmbiencePlaying);
        Assert.False(pausedPoll.AmbienceActive);

        // Unpaused + NoSignal -> ambience must remain stopped
        await companion.Client.PostTelemetryAsync(activeSnap with { IsPaused = false, CommNetState = "NoSignal", SignalStrength = 0.0 });
        var noSigHealth = await companion.Client.GetHealthAsync();
        var noSigPoll = await companion.Client.PollChatterAsync(0);
        Assert.False(noSigHealth.AmbiencePlaying);
        Assert.False(noSigPoll.AmbienceActive);
    }

    [Fact]
    [Trait("Feature", "F07")]
    public async Task T5_03_SteadyTelemetryIdleChatter_ProducesVariedCleanOutputsOnNpu()
    {
        await using var companion = await CompanionHarness.StartServeAsync();
        await companion.Client.PostConfigAsync(new CompanionConfigUpdateDto
        {
            Language = "de",
            IdleChatterEnabled = false,
            AmbienceEnabled = false,
            MasterVolume = 1.0f,
            VoiceVolume = 1.0f
        });

        var steadySnap = ContractValidator.CreateSampleTelemetry(
            vesselName: "Orbiter-7",
            bodyName: "Kerbin",
            situation: "ORBITING",
            altitudeM: 92000,
            speedMps: 2265,
            geeForce: 0.0,
            dynamicPressureKpa: 0.0,
            isManned: true,
            crewNames: ["Jebediah Kerman"],
            commNetState: "Green");

        await companion.Client.PostTelemetryAsync(steadySnap);

        var subs = new List<SubtitleItemDto>();
        long cursor = 0;
        for (int i = 0; i < 4; i++)
        {
            await companion.Client.PostEventAsync(new FlightEventRequestDto
            {
                EventType = "IdleChatter",
                TelemetrySnapshot = steadySnap,
                Details = "Steady orbital cruise"
            });

            var batch = await companion.Client.WaitForNewSubtitlesAsync(cursor, 1, TimeSpan.FromSeconds(45));
            subs.AddRange(batch);
            cursor = subs[^1].Id;

            if (i < 3)
                await Task.Delay(2800);
        }

        Assert.Equal(4, subs.Count);
        var distinctEn = subs.Select(s => s.TextEn.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        var distinctEs = subs.Select(s => s.SpanishText.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        Assert.True(distinctEn >= 2, $"Expected >= 2 distinct TextEn across 4 steady IdleChatter calls, got {distinctEn}: [{string.Join(" | ", subs.Select(s => s.TextEn))}]");
        Assert.True(distinctEs >= 2, $"Expected >= 2 distinct SpanishText across 4 steady IdleChatter calls, got {distinctEs}.");

        foreach (var sub in subs)
        {
            Assert.DoesNotContain("**", sub.TextDe);
            Assert.DoesNotContain("**", sub.TextEn);
            Assert.DoesNotContain("**", sub.SpanishText);
            Assert.DoesNotContain("\",", sub.TextDe);
            Assert.DoesNotContain("\",", sub.TextEn);
            Assert.NotEqual(sub.TextDe.Trim(), sub.TextEn.Trim(), StringComparer.OrdinalIgnoreCase);
        }
    }

    [Fact]
    [Trait("Feature", "F09")]
    public async Task T5_04_MultiCrewRotation_ExercisesValentinaOnIdleAndStageSeparation()
    {
        await using var companion = await CompanionHarness.StartServeAsync();
        await companion.Client.PostConfigAsync(new CompanionConfigUpdateDto
        {
            Language = "en",
            IdleChatterEnabled = false,
            AmbienceEnabled = false,
            MasterVolume = 1.0f,
            VoiceVolume = 1.0f
        });

        var twoCrewSnap = ContractValidator.CreateSampleTelemetry(
            vesselName: "Gemini-K2",
            bodyName: "Kerbin",
            situation: "FLYING",
            isManned: true,
            crewNames: ["Jebediah Kerman", "Valentina Kerman"],
            commNetState: "Green");
        await companion.Client.PostTelemetryAsync(twoCrewSnap);

        string[] events = ["IdleChatter", "StageSeparation", "IdleChatter", "StageSeparation"];
        var subs = new List<SubtitleItemDto>();
        long cursor = 0;
        for (int i = 0; i < events.Length; i++)
        {
            await companion.Client.PostEventAsync(new FlightEventRequestDto
            {
                EventType = events[i],
                TelemetrySnapshot = twoCrewSnap,
                Details = $"Crew rotation check #{i + 1}"
            });

            var batch = await companion.Client.WaitForNewSubtitlesAsync(cursor, 1, TimeSpan.FromSeconds(45));
            subs.AddRange(batch);
            cursor = subs[^1].Id;

            if (i < events.Length - 1)
                await Task.Delay(2800);
        }

        Assert.Equal(4, subs.Count);
        var speakers = subs.Select(s => s.Speaker).ToArray();
        Assert.Contains("CapCom", speakers, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("Jebediah Kerman", speakers, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("Valentina Kerman", speakers, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    [Trait("Feature", "F04")]
    public async Task T5_05_PlasmaBlackout_IdleSchedulerEmitsBoundedStaticBursts()
    {
        await using var companion = await CompanionHarness.StartServeAsync();
        await companion.Client.PostConfigAsync(new CompanionConfigUpdateDto
        {
            Language = "de",
            IdleChatterEnabled = true,
            ChatterFrequencySeconds = 2.0,
            AmbienceEnabled = false,
            MasterVolume = 1.0f,
            VoiceVolume = 1.0f
        });

        var plasmaSnap = ContractValidator.CreateSampleTelemetry(
            vesselName: "Reentry-1",
            bodyName: "Kerbin",
            situation: "FLYING",
            altitudeM: 32000,
            speedMps: 2150,
            geeForce: 5.5,
            isManned: true,
            crewNames: ["Jebediah Kerman"],
            commNetState: "PlasmaBlackout",
            signalStrength: 0.0,
            inPlasma: true);

        await companion.Client.PostTelemetryAsync(plasmaSnap);
        await Task.Delay(4500);

        var poll = await companion.Client.PollChatterAsync(0);
        Assert.Equal("PlasmaBlackout", poll.CurrentCommNetState, ignoreCase: true);
        Assert.InRange(poll.Items.Length, 1, 3);
        Assert.All(poll.Items, i =>
        {
            Assert.Equal("IdleChatter", i.EventType, ignoreCase: true);
            Assert.Equal("PlasmaBlackout", i.CommNetState, ignoreCase: true);
            Assert.InRange(i.DurationSec, 0.85, 1.15);
        });

        var wavs = companion.ListWavFiles();
        Assert.NotEmpty(wavs);
        foreach (var wav in wavs)
        {
            var rep = await SpectralAnalyzer.AnalyzeFileAsync(wav);
            Assert.True(rep.SpectralFlatness >= 0.40 && rep.VoicedFrameRatio < 0.08,
                $"Expected static burst for PlasmaBlackout WAV '{wav}' (flatness={rep.SpectralFlatness:F2}, voiced={rep.VoicedFrameRatio:F2}).");
        }
    }
}
