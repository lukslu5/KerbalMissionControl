using System.Net;
using KspMissionControl.E2ETests.Infrastructure;
using Xunit;

namespace KspMissionControl.E2ETests.Tier2_BoundaryAndCornerCases;

[Trait("Tier", "Tier2")]
[Trait("Feature", "F04")]
public sealed class F04_CommNetBoundaryTests
{
    [Fact]
    public async Task T2_F04_SignalStrengthZeroPointZero_WithGreenEnum_SafeHandling()
    {
        await using var companion = await CompanionHarness.StartServeAsync();
        var snap = ContractValidator.CreateSampleTelemetry(commNetState: "Green", signalStrength: 0.0);
        var status = await companion.Client.PostTelemetryAsync(snap);
        Assert.Equal(HttpStatusCode.OK, status);

        await companion.Client.PostEventAsync(new FlightEventRequestDto { EventType = "Launch", TelemetrySnapshot = snap });
        await Task.Delay(2000);
        var health = await companion.Client.GetHealthAsync();
        Assert.True(health.Ready);
    }

    [Fact]
    public async Task T2_F04_SignalStrengthZeroPointZeroOne_OrangeSevereDegradation()
    {
        await using var companion = await CompanionHarness.StartServeAsync();
        var greenSnap = ContractValidator.CreateSampleTelemetry(commNetState: "Green", signalStrength: 1.0);
        await companion.Client.PostTelemetryAsync(greenSnap);
        await companion.Client.PostEventAsync(new FlightEventRequestDto { EventType = "Launch", TelemetrySnapshot = greenSnap });
        var first = await companion.Client.WaitForNewSubtitlesAsync(0, 1, TimeSpan.FromSeconds(45));
        var greenWavs = await companion.WaitForWavFilesAsync(1, TimeSpan.FromSeconds(15));
        var greenRep = await SpectralAnalyzer.AnalyzeFileAsync(greenWavs[0]);

        await Task.Delay(3200);
        var weakOrange = ContractValidator.CreateSampleTelemetry(commNetState: "Orange", signalStrength: 0.01);
        await companion.Client.PostTelemetryAsync(weakOrange);
        await companion.Client.PostEventAsync(new FlightEventRequestDto { EventType = "LowFuel", TelemetrySnapshot = weakOrange });
        await companion.Client.WaitForNewSubtitlesAsync(first[^1].Id, 1, TimeSpan.FromSeconds(45));
        var allWavs = await companion.WaitForWavFilesAsync(greenWavs.Count + 1, TimeSpan.FromSeconds(15));
        var orangeRep = await SpectralAnalyzer.AnalyzeFileAsync(allWavs[^1]);

        Assert.True(
            (orangeRep.NoiseFloorDbfs >= -26.0 && orangeRep.NoiseFloorDbfs >= greenRep.NoiseFloorDbfs + 6.0) ||
            orangeRep.MicroDropoutCount >= 1,
            $"Severe Orange (0.01) did not degrade vs Green: GreenFloor={greenRep.NoiseFloorDbfs:F1}, OrangeFloor={orangeRep.NoiseFloorDbfs:F1}, Dropouts={orangeRep.MicroDropoutCount}");
    }

    [Fact]
    public async Task T2_F04_RapidGreenToBlackoutToGreenTransition_RecoversCleanly()
    {
        await using var companion = await CompanionHarness.StartServeAsync();

        await companion.Client.PostTelemetryAsync(ContractValidator.CreateSampleTelemetry(commNetState: "Green", signalStrength: 1.0, inPlasma: false));
        await companion.Client.PostTelemetryAsync(ContractValidator.CreateSampleTelemetry(commNetState: "PlasmaBlackout", signalStrength: 0.0, inPlasma: true));
        await companion.Client.PostTelemetryAsync(ContractValidator.CreateSampleTelemetry(commNetState: "Green", signalStrength: 0.95, inPlasma: false));

        var recoveredSnap = ContractValidator.CreateSampleTelemetry(commNetState: "Green", signalStrength: 0.95, inPlasma: false);
        await companion.Client.PostEventAsync(new FlightEventRequestDto { EventType = "PlasmaBlackoutExit", TelemetrySnapshot = recoveredSnap });
        var items = await companion.Client.WaitForNewSubtitlesAsync(0, 1, TimeSpan.FromSeconds(45));
        Assert.Equal("Green", items[0].CommNetState, ignoreCase: true);
    }

    [Fact]
    public async Task T2_F04_PlasmaBlackoutDuringActiveTransmission_AppliesBlackout()
    {
        await using var companion = await CompanionHarness.StartServeAsync();
        var plasmaSnap = ContractValidator.CreateSampleTelemetry(
            altitudeM: 29000,
            speedMps: 2300,
            geeForce: 7.0,
            commNetState: "PlasmaBlackout",
            signalStrength: 0.0,
            inPlasma: true);

        await companion.Client.PostTelemetryAsync(plasmaSnap);
        await companion.Client.PostEventAsync(new FlightEventRequestDto
        {
            EventType = "HardReentry",
            TelemetrySnapshot = plasmaSnap,
            Details = "Reentry blackout active"
        });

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
    public async Task T2_F04_InvalidCommNetEnumString_DefaultsSafelyWithout500()
    {
        await using var companion = await CompanionHarness.StartServeAsync();
        var rawJson = ContractValidator.Serialize(ContractValidator.CreateSampleTelemetry())
            .Replace("\"Green\"", "\"PurpleUnknown\"");

        var (status, _) = await companion.Client.PostRawAsync("/telemetry", rawJson);
        Assert.True((int)status != 500, $"Companion returned 500 Internal Server Error on unknown CommNetState.");

        var health = await companion.Client.GetHealthAsync();
        Assert.True(health.Ready);
    }
}
