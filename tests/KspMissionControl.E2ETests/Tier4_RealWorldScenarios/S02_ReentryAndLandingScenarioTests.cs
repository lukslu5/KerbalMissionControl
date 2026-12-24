using KspMissionControl.E2ETests.Infrastructure;
using Xunit;

namespace KspMissionControl.E2ETests.Tier4_RealWorldScenarios;

[Trait("Tier", "Tier4")]
[Trait("Feature", "F16")]
public sealed class S02_ReentryAndLandingScenarioTests
{
    [Fact]
    public async Task T4_S02_AtmosphericReentry_PlasmaBlackoutToLanding_BehavesAuthentically()
    {
        await using var companion = await CompanionHarness.StartServeAsync();
        await companion.Client.PostConfigAsync(new CompanionConfigUpdateDto
        {
            Language = "de",
            IdleChatterEnabled = false,
            AmbienceEnabled = false
        });

        // 1. De-orbit entry (Green)
        var entrySnap = ContractValidator.CreateSampleTelemetry(
            situation: "FLYING", altitudeM: 62000, speedMps: 2200, geeForce: 1.5, commNetState: "Green", signalStrength: 0.9);
        await companion.Client.PostTelemetryAsync(entrySnap);
        await companion.Client.PostEventAsync(new FlightEventRequestDto { EventType = "HardReentry", TelemetrySnapshot = entrySnap });
        var sub1 = await companion.Client.WaitForNewSubtitlesAsync(0, 1, TimeSpan.FromSeconds(45));
        long cursor = sub1[^1].Id;
        int wavAfterEntry = (await companion.WaitForWavFilesAsync(1, TimeSpan.FromSeconds(15))).Count;

        // 2. Plasma Blackout
        await Task.Delay(3200);
        var blackoutSnap = ContractValidator.CreateSampleTelemetry(
            situation: "FLYING", altitudeM: 31000, speedMps: 2050, geeForce: 6.4,
            commNetState: "PlasmaBlackout", signalStrength: 0.0, inPlasma: true);
        await companion.Client.PostTelemetryAsync(blackoutSnap);
        await companion.Client.PostEventAsync(new FlightEventRequestDto { EventType = "PlasmaBlackoutEnter", TelemetrySnapshot = blackoutSnap });
        await Task.Delay(3000);
        var blackoutPoll = await companion.Client.PollChatterAsync(cursor);
        Assert.Equal("PlasmaBlackout", blackoutPoll.CurrentCommNetState, ignoreCase: true);

        var wavsMid = companion.ListWavFiles();
        foreach (var bw in wavsMid.Skip(wavAfterEntry))
        {
            var rep = await SpectralAnalyzer.AnalyzeFileAsync(bw);
            Assert.True(rep.PeakDbfs <= -60.0 || (rep.SpectralFlatness >= 0.40 && rep.VoicedFrameRatio < 0.08),
                $"PlasmaBlackout audio leaked intelligible speech: Flatness={rep.SpectralFlatness:F2}, Voiced={rep.VoicedFrameRatio:F2}");
        }
        if (blackoutPoll.Items.Length > 0)
            cursor = blackoutPoll.Items[^1].Id;

        // 3. Droop / Parachute (Orange)
        await Task.Delay(3200);
        var orangeSnap = ContractValidator.CreateSampleTelemetry(
            situation: "FLYING", altitudeM: 6500, speedMps: 185, geeForce: 2.2,
            commNetState: "Orange", signalStrength: 0.18, inPlasma: false);
        await companion.Client.PostTelemetryAsync(orangeSnap);
        await companion.Client.PostEventAsync(new FlightEventRequestDto { EventType = "PlasmaBlackoutExit", TelemetrySnapshot = orangeSnap });
        var subOrange = await companion.Client.WaitForNewSubtitlesAsync(cursor, 1, TimeSpan.FromSeconds(45));
        cursor = subOrange[^1].Id;
        Assert.Equal("Orange", subOrange[^1].CommNetState, ignoreCase: true);

        // 4. Touchdown (Green)
        await Task.Delay(3200);
        var landingSnap = ContractValidator.CreateSampleTelemetry(
            situation: "LANDED", altitudeM: 42, speedMps: 0.0, geeForce: 1.0,
            commNetState: "Green", signalStrength: 0.99, inPlasma: false);
        await companion.Client.PostTelemetryAsync(landingSnap);
        await companion.Client.PostEventAsync(new FlightEventRequestDto { EventType = "Landing", TelemetrySnapshot = landingSnap });
        var subLand = await companion.Client.WaitForNewSubtitlesAsync(cursor, 1, TimeSpan.FromSeconds(45));
        Assert.Equal("Green", subLand[^1].CommNetState, ignoreCase: true);

        var finalWavs = await companion.WaitForWavFilesAsync(wavAfterEntry + 2, TimeSpan.FromSeconds(15));
        var landRep = await SpectralAnalyzer.AnalyzeFileAsync(finalWavs[^1]);
        Assert.True(landRep.BandEnergy300To3000 >= 0.80);
    }
}
