using KspMissionControl.E2ETests.Infrastructure;
using Xunit;

namespace KspMissionControl.E2ETests.Tier4_RealWorldScenarios;

[Trait("Tier", "Tier4")]
[Trait("Feature", "F16")]
public sealed class S03_UnmannedDeepSpaceProbeScenarioTests
{
    [Fact]
    public async Task T4_S03_UnmannedDunaProbe_PingsCapComDegradationAndNoSignal()
    {
        await using var companion = await CompanionHarness.StartServeAsync();
        await companion.Client.PostConfigAsync(new CompanionConfigUpdateDto
        {
            Language = "en",
            IdleChatterEnabled = false,
            AmbienceEnabled = false
        });

        // Green Science event
        var greenProbe = ContractValidator.CreateSampleTelemetry(
            vesselName: "Duna Odyssey",
            bodyName: "Duna",
            situation: "ORBITING",
            altitudeM: 180000,
            isManned: false,
            crewNames: [],
            commNetState: "Green",
            signalStrength: 0.92);
        await companion.Client.PostTelemetryAsync(greenProbe);
        await companion.Client.PostEventAsync(new FlightEventRequestDto { EventType = "ScienceTransmission", TelemetrySnapshot = greenProbe });
        var s1 = await companion.Client.WaitForNewSubtitlesAsync(0, 1, TimeSpan.FromSeconds(45));
        long cursor = s1[^1].Id;

        // Orange Orbit event
        await Task.Delay(3200);
        var orangeProbe = greenProbe with { CommNetState = "Orange", SignalStrength = 0.16 };
        await companion.Client.PostTelemetryAsync(orangeProbe);
        await companion.Client.PostEventAsync(new FlightEventRequestDto { EventType = "OrbitAchieved", TelemetrySnapshot = orangeProbe });
        var s2 = await companion.Client.WaitForNewSubtitlesAsync(cursor, 1, TimeSpan.FromSeconds(45));
        cursor = s2[^1].Id;

        var allSubs = s1.Concat(s2).ToArray();
        Assert.DoesNotContain(allSubs, s => ContractValidator.IsKerbalRole(s.SpeakerRole));
        Assert.Contains(allSubs, s => s.IsProbePing || s.SpeakerRole.Equals("MissionControl", StringComparison.OrdinalIgnoreCase));

        var wavs = await companion.WaitForWavFilesAsync(2, TimeSpan.FromSeconds(15));
        var reports = new List<SpectralReport>();
        foreach (var w in wavs)
            reports.Add(await SpectralAnalyzer.AnalyzeFileAsync(w));

        Assert.Contains(reports, r => r.BandEnergy1kTo3k >= 0.70 || r.BandEnergy300To3000 >= 0.75);

        // NoSignal phase
        await Task.Delay(3200);
        var noSigProbe = greenProbe with { CommNetState = "NoSignal", SignalStrength = 0.0 };
        await companion.Client.PostTelemetryAsync(noSigProbe);
        var poll = await companion.Client.PollChatterAsync(cursor);
        Assert.Equal("NoSignal", poll.CurrentCommNetState, ignoreCase: true);
    }
}
