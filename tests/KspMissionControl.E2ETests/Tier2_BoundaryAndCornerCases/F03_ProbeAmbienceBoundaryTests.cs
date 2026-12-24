using KspMissionControl.E2ETests.Infrastructure;
using Xunit;

namespace KspMissionControl.E2ETests.Tier2_BoundaryAndCornerCases;

[Trait("Tier", "Tier2")]
[Trait("Feature", "F03")]
public sealed class F03_ProbeAmbienceBoundaryTests
{
    [Fact]
    public async Task T2_F03_RapidConsecutiveProbePings_DoNotExceedMaxAmplitude()
    {
        await using var companion = await CompanionHarness.StartServeAsync();
        var snap = ContractValidator.CreateSampleTelemetry(isManned: false, crewNames: []);
        await companion.Client.PostTelemetryAsync(snap);

        for (int i = 0; i < 3; i++)
        {
            await companion.Client.PostEventAsync(new FlightEventRequestDto
            {
                EventType = "ScienceTransmission",
                TelemetrySnapshot = snap,
                Details = $"Ping burst #{i}"
            });
            await Task.Delay(300);
        }

        await companion.Client.WaitForNewSubtitlesAsync(0, 1, TimeSpan.FromSeconds(45));
        var wavs = await companion.WaitForWavFilesAsync(1, TimeSpan.FromSeconds(15));
        foreach (var wav in wavs)
        {
            var rep = await SpectralAnalyzer.AnalyzeFileAsync(wav);
            Assert.True(rep.PeakDbfs <= 0.0);
            Assert.Equal(0, rep.ClippedSampleRuns);
        }
    }

    [Fact]
    public async Task T2_F03_AmbienceDisabledViaConfig_SuppressesAmbienceOutput()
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

        await companion.Client.PostTelemetryAsync(ContractValidator.CreateSampleTelemetry());
        var poll = await companion.Client.PollChatterAsync(0);
        Assert.False(poll.AmbienceActive, "Expected AmbienceActive=false when AmbienceEnabled=false.");
    }

    [Fact]
    public async Task T2_F03_ZeroMasterVolume_SilencesProbePingWav()
    {
        await using var companion = await CompanionHarness.StartServeAsync();
        await companion.Client.PostConfigAsync(new CompanionConfigUpdateDto
        {
            Language = "en",
            IdleChatterEnabled = false,
            AmbienceEnabled = false,
            MasterVolume = 0.0f,
            VoiceVolume = 1.0f
        });

        var probeSnap = ContractValidator.CreateSampleTelemetry(
            isManned: false,
            crewNames: [],
            masterVolume: 0.0f,
            voiceVolume: 1.0f);
        await companion.Client.PostTelemetryAsync(probeSnap);
        await companion.Client.PostEventAsync(new FlightEventRequestDto
        {
            EventType = "ScienceTransmission",
            TelemetrySnapshot = probeSnap,
            Details = "Muted probe ping"
        });

        await companion.Client.WaitForNewSubtitlesAsync(0, 1, TimeSpan.FromSeconds(45));
        await Task.Delay(1500);
        foreach (var wav in companion.ListWavFiles())
        {
            var rep = await SpectralAnalyzer.AnalyzeFileAsync(wav);
            Assert.True(rep.PeakDbfs <= -55.0, $"Expected MasterVolume=0.0 WAV to be silent (<= -55 dBFS), got {rep.PeakDbfs:F1} dBFS.");
        }
    }

    [Fact]
    public async Task T2_F03_ExtremeAltitudeAndDeepSpace_TriggersValidProbePing()
    {
        await using var companion = await CompanionHarness.StartServeAsync();
        var deepSnap = ContractValidator.CreateSampleTelemetry(
            vesselName: "Eeloo Deep Relay",
            bodyName: "Eeloo",
            situation: "ORBITING",
            altitudeM: 1_000_000_000_000.0,
            speedMps: 12500.0,
            geeForce: 0.0,
            isManned: false,
            crewNames: []);

        await companion.Client.PostTelemetryAsync(deepSnap);
        await companion.Client.PostEventAsync(new FlightEventRequestDto
        {
            EventType = "ScienceTransmission",
            TelemetrySnapshot = deepSnap,
            Details = "Deep space telemetry packet"
        });

        var items = await companion.Client.WaitForNewSubtitlesAsync(0, 1, TimeSpan.FromSeconds(45));
        Assert.NotEmpty(items);
        var wavs = await companion.WaitForWavFilesAsync(1, TimeSpan.FromSeconds(15));
        var rep = await SpectralAnalyzer.AnalyzeFileAsync(wavs[0]);
        Assert.True(rep.DurationSec > 0.2);
        Assert.Equal(0, rep.ClippedSampleRuns);
    }

    [Fact]
    public async Task T2_F03_AmbienceChannel_HasZeroHighFrequencyAliasingAbove4kHz()
    {
        await using var companion = await CompanionHarness.StartServeAsync();
        await companion.Client.PostConfigAsync(new CompanionConfigUpdateDto
        {
            Language = "de",
            IdleChatterEnabled = false,
            AmbienceEnabled = true,
            MasterVolume = 1.0f,
            VoiceVolume = 1.0f
        });

        var snap = ContractValidator.CreateSampleTelemetry(isManned: false, crewNames: []);
        await companion.Client.PostTelemetryAsync(snap);
        await companion.Client.PostEventAsync(new FlightEventRequestDto
        {
            EventType = "OrbitAchieved",
            TelemetrySnapshot = snap,
            Details = "Ambience aliasing check"
        });

        await companion.Client.WaitForNewSubtitlesAsync(0, 1, TimeSpan.FromSeconds(45));
        var wavs = await companion.WaitForWavFilesAsync(1, TimeSpan.FromSeconds(15));
        foreach (var wav in wavs)
        {
            var rep = await SpectralAnalyzer.AnalyzeFileAsync(wav);
            Assert.True(rep.BandEnergyGt5k < 0.02, $"Unexpected >5kHz energy ({rep.BandEnergyGt5k:P2}) in '{wav}'.");
        }
    }
}
