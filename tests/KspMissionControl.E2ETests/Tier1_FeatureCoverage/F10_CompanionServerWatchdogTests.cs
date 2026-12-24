using System.Net;
using KspMissionControl.E2ETests.Infrastructure;
using Xunit;

namespace KspMissionControl.E2ETests.Tier1_FeatureCoverage;

[Trait("Tier", "Tier1")]
[Trait("Feature", "F10")]
public sealed class F10_CompanionServerWatchdogTests
{
    [Fact]
    public async Task T1_F10_ServeMode_BindsLoopbackPortAndRespondsHealthy()
    {
        await using var companion = await CompanionHarness.StartServeAsync();
        Assert.Equal("127.0.0.1", companion.BaseUri.Host);
        var health = await companion.Client.GetHealthAsync();
        Assert.True(health.Ready);
    }

    [Fact]
    public async Task T1_F10_PostTelemetryAndEvent_ReturnExpectedStatusCodes()
    {
        await using var companion = await CompanionHarness.StartServeAsync();
        var snap = ContractValidator.CreateSampleTelemetry();

        var tStatus = await companion.Client.PostTelemetryAsync(snap);
        Assert.Equal(HttpStatusCode.OK, tStatus);

        var eStatus = await companion.Client.PostEventAsync(new FlightEventRequestDto
        {
            EventType = "Launch",
            TelemetrySnapshot = snap,
            Details = "HTTP status verification"
        });
        Assert.True(eStatus is HttpStatusCode.OK or HttpStatusCode.Accepted);
    }

    [Fact]
    public async Task T1_F10_PostShutdown_FlushesAndExitsWithZero()
    {
        await using var companion = await CompanionHarness.StartServeAsync();
        var exitCode = await companion.GracefulShutdownAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(0, exitCode);
        Assert.True(companion.HasExited);
    }

    [Fact]
    public async Task T1_F10_ParentPidWatchdog_ExitsWhenParentTerminates()
    {
        var result = await CompanionHarness.RunParentKillWatchdogAsync(
            readyTimeout: TimeSpan.FromSeconds(90),
            watchdogTimeout: TimeSpan.FromSeconds(10));

        Assert.True(
            result.CompanionExitedWithinTimeout,
            $"Companion PID {result.CompanionPid} did not exit after dummy parent {result.DummyParentPid} was killed!\nSTDOUT:\n{result.CompanionStdout}\nSTDERR:\n{result.CompanionStderr}");
    }

    [Fact]
    public async Task T1_F10_PortArgument_RespectsCustomLoopbackPort()
    {
        int customPort = CompanionHarness.AllocateFreeLoopbackPort();
        await using var companion = await CompanionHarness.StartServeAsync(port: customPort);
        Assert.Equal(customPort, companion.Port);
        var health = await companion.Client.GetHealthAsync();
        Assert.True(health.Ready);
    }
}
