using KspMissionControl.E2ETests.Infrastructure;
using Xunit;

namespace KspMissionControl.E2ETests.Tier1_FeatureCoverage;

[Trait("Tier", "Tier1")]
[Trait("Feature", "F12")]
public sealed class F12_FlightEventMonitorTests
{
    [Fact]
    public void T1_F12_BridgeAssembly_ReferencesRequiredGameEventsHooks()
    {
        var bridgePath = TestEnvironment.RequireBridgeDll();
        var report = AssemblyInspector.Inspect(bridgePath);

        Assert.Contains(report.TypeReferences, t => t.Contains("GameEvents", StringComparison.Ordinal));
        Assert.Contains(report.TypeReferences, t => t.Contains("FlightGlobals", StringComparison.Ordinal));
        Assert.Contains(report.MemberReferences, m =>
            m.Contains("onLaunch", StringComparison.OrdinalIgnoreCase) ||
            m.Contains("onStageSeparation", StringComparison.OrdinalIgnoreCase) ||
            m.Contains("onVesselSituationChange", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void T1_F12_BridgeAssembly_ReadsCommNetInPlasmaAndSignal()
    {
        var bridgePath = TestEnvironment.RequireBridgeDll();
        var report = AssemblyInspector.Inspect(bridgePath);

        Assert.Contains(report.TypeReferences, t => t.Contains("CommNet", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(report.MemberReferences, m =>
            m.Contains("InPlasma", StringComparison.OrdinalIgnoreCase) ||
            m.Contains("SignalStrength", StringComparison.OrdinalIgnoreCase) ||
            m.Contains("IsConnected", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task T1_F12_CompanionEventPipeline_HandlesAll10MajorFlightEvents()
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

        string[] events =
        [
            "Launch", "MaxQ", "StageSeparation", "Meco", "OrbitAchieved",
            "LowFuel", "HardReentry", "Landing", "Docking", "Eva"
        ];

        long cursor = 0;
        var seenEvents = new List<string>();
        foreach (var evt in events)
        {
            var snap = ContractValidator.CreateSampleTelemetry(
                altitudeM: evt == "OrbitAchieved" ? 85000 : 12000,
                dynamicPressureKpa: evt == "MaxQ" ? 38.0 : 5.0,
                geeForce: evt == "HardReentry" ? 6.5 : 1.5);
            await companion.Client.PostTelemetryAsync(snap);
            await companion.Client.PostEventAsync(new FlightEventRequestDto
            {
                EventType = evt,
                TelemetrySnapshot = snap,
                Details = $"E2E major event {evt}"
            });

            var received = await companion.Client.WaitForNewSubtitlesAsync(cursor, 1, TimeSpan.FromSeconds(45));
            cursor = received[^1].Id;
            seenEvents.Add(received[^1].EventType);
            await Task.Delay(3200);
        }

        Assert.Equal(events.Length, seenEvents.Count);
    }

    [Fact]
    public async Task T1_F12_HighDynamicPressureAndLowFuel_TriggerDistinctEvents()
    {
        await using var companion = await CompanionHarness.StartServeAsync();
        var maxQSnap = ContractValidator.CreateSampleTelemetry(dynamicPressureKpa: 41.2, altitudeM: 11500, speedMps: 450);
        await companion.Client.PostTelemetryAsync(maxQSnap);
        await companion.Client.PostEventAsync(new FlightEventRequestDto
        {
            EventType = "MaxQ",
            TelemetrySnapshot = maxQSnap,
            Details = "Peak dynamic pressure"
        });
        var first = await companion.Client.WaitForNewSubtitlesAsync(0, 1, TimeSpan.FromSeconds(45));

        await Task.Delay(3200);
        var lowFuelSnap = ContractValidator.CreateSampleTelemetry(altitudeM: 92000, speedMps: 2150);
        await companion.Client.PostTelemetryAsync(lowFuelSnap);
        await companion.Client.PostEventAsync(new FlightEventRequestDto
        {
            EventType = "LowFuel",
            TelemetrySnapshot = lowFuelSnap,
            Details = "LiquidFuel below 10%"
        });
        var second = await companion.Client.WaitForNewSubtitlesAsync(first[^1].Id, 1, TimeSpan.FromSeconds(45));

        Assert.Equal("MaxQ", first[0].EventType, ignoreCase: true);
        Assert.Equal("LowFuel", second[0].EventType, ignoreCase: true);
        Assert.NotEqual(first[0].TextEn, second[0].TextEn);
    }

    [Fact]
    public async Task T1_F12_SituationTransitions_UpdateSubtitleContext()
    {
        await using var companion = await CompanionHarness.StartServeAsync();
        var ascentSnap = ContractValidator.CreateSampleTelemetry(situation: "FLYING", bodyName: "Kerbin", altitudeM: 5000);
        await companion.Client.PostTelemetryAsync(ascentSnap);
        await companion.Client.PostEventAsync(new FlightEventRequestDto { EventType = "Launch", TelemetrySnapshot = ascentSnap });
        var first = await companion.Client.WaitForNewSubtitlesAsync(0, 1, TimeSpan.FromSeconds(45));

        await Task.Delay(3200);
        var orbitSnap = ContractValidator.CreateSampleTelemetry(situation: "ORBITING", bodyName: "Mun", altitudeM: 35000);
        await companion.Client.PostTelemetryAsync(orbitSnap);
        await companion.Client.PostEventAsync(new FlightEventRequestDto { EventType = "OrbitAchieved", TelemetrySnapshot = orbitSnap });
        var second = await companion.Client.WaitForNewSubtitlesAsync(first[^1].Id, 1, TimeSpan.FromSeconds(45));

        Assert.NotEqual(first[0].Id, second[0].Id);
        Assert.NotEqual(first[0].SpanishText, second[0].SpanishText);
    }
}
