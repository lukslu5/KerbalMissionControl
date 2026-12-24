using KspMissionControl.E2ETests.Infrastructure;
using Xunit;

namespace KspMissionControl.E2ETests.Tier2_BoundaryAndCornerCases;

[Trait("Tier", "Tier2")]
[Trait("Feature", "F12")]
public sealed class F12_FlightMonitorBoundaryTests
{
    [Fact]
    public void T2_F12_NullActiveVessel_DoesNotThrowInTelemetryMonitor()
    {
        var bridgePath = TestEnvironment.RequireBridgeDll();
        var report = AssemblyInspector.Inspect(bridgePath);

        Assert.Contains(report.MemberReferences, m => m.Contains("ActiveVessel", StringComparison.Ordinal));
        var kspDir = TestEnvironment.RequireKspDir();
        var logPath = Path.Combine(kspDir, "KSP.log");
        Assert.True(File.Exists(logPath));
        var lines = File.ReadAllLines(logPath);
        Assert.DoesNotContain(lines, l =>
            l.Contains("KspMissionControl", StringComparison.OrdinalIgnoreCase) &&
            l.Contains("NullReferenceException", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task T2_F12_VesselWithZeroCrewAndZeroCommNet_HandledGracefully()
    {
        await using var companion = await CompanionHarness.StartServeAsync();
        var snap = ContractValidator.CreateSampleTelemetry(
            isManned: false,
            crewNames: [],
            commNetState: "NoSignal",
            signalStrength: 0.0);

        var status = await companion.Client.PostTelemetryAsync(snap);
        Assert.Equal(System.Net.HttpStatusCode.OK, status);

        var poll = await companion.Client.PollChatterAsync(0);
        Assert.Equal("NoSignal", poll.CurrentCommNetState, ignoreCase: true);
    }

    [Fact]
    public async Task T2_F12_RapidStagingSpam_RateLimitedBeforeCompanionPost()
    {
        await using var companion = await CompanionHarness.StartServeAsync();
        var snap = ContractValidator.CreateSampleTelemetry();
        await companion.Client.PostTelemetryAsync(snap);

        for (int i = 0; i < 8; i++)
        {
            await companion.Client.PostEventAsync(new FlightEventRequestDto
            {
                EventType = "StageSeparation",
                TelemetrySnapshot = snap,
                Details = $"Stage spam {i}"
            });
        }

        await Task.Delay(5000);
        var poll = await companion.Client.PollChatterAsync(0);
        Assert.InRange(poll.Items.Length, 1, 2);
    }

    [Fact]
    public async Task T2_F12_AtmosphericVsVacuumReentryBoundary_HandledCorrectly()
    {
        await using var companion = await CompanionHarness.StartServeAsync();

        var vacSnap = ContractValidator.CreateSampleTelemetry(
            bodyName: "Mun",
            altitudeM: 8000,
            speedMps: 450,
            dynamicPressureKpa: 0.0,
            inPlasma: false,
            commNetState: "Green");
        await companion.Client.PostTelemetryAsync(vacSnap);
        await companion.Client.PostEventAsync(new FlightEventRequestDto { EventType = "Landing", TelemetrySnapshot = vacSnap });
        var vacItems = await companion.Client.WaitForNewSubtitlesAsync(0, 1, TimeSpan.FromSeconds(45));
        Assert.Equal("Green", vacItems[0].CommNetState, ignoreCase: true);

        await Task.Delay(3200);
        var atmoPlasma = ContractValidator.CreateSampleTelemetry(
            bodyName: "Kerbin",
            altitudeM: 34000,
            speedMps: 2250,
            dynamicPressureKpa: 18.5,
            geeForce: 5.8,
            inPlasma: true,
            commNetState: "PlasmaBlackout",
            signalStrength: 0.0);
        await companion.Client.PostTelemetryAsync(atmoPlasma);
        var poll = await companion.Client.PollChatterAsync(vacItems[^1].Id);
        Assert.Equal("PlasmaBlackout", poll.CurrentCommNetState, ignoreCase: true);
    }

    [Fact]
    public async Task T2_F12_EvaKerbalVesselType_RecognizedWithoutException()
    {
        await using var companion = await CompanionHarness.StartServeAsync();
        var evaSnap = ContractValidator.CreateSampleTelemetry(
            vesselName: "Jebediah Kerman",
            situation: "ORBITING",
            altitudeM: 90000,
            isManned: true,
            crewNames: ["Jebediah Kerman"]);

        await companion.Client.PostTelemetryAsync(evaSnap);
        await companion.Client.PostEventAsync(new FlightEventRequestDto
        {
            EventType = "Eva",
            TelemetrySnapshot = evaSnap,
            Details = "Kerbal on EVA outside capsule"
        });

        var items = await companion.Client.WaitForNewSubtitlesAsync(0, 1, TimeSpan.FromSeconds(45));
        Assert.Equal("Eva", items[0].EventType, ignoreCase: true);
    }
}
