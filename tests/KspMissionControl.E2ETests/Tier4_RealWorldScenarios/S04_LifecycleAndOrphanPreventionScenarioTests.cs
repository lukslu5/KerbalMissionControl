using System.Diagnostics;
using KspMissionControl.E2ETests.Infrastructure;
using Xunit;

namespace KspMissionControl.E2ETests.Tier4_RealWorldScenarios;

[Trait("Tier", "Tier4")]
[Trait("Feature", "F16")]
public sealed class S04_LifecycleAndOrphanPreventionScenarioTests
{
    [Fact]
    public async Task T4_S04_CompanionLifecycle_GracefulShutdownAndAbruptParentKill_ZeroOrphans()
    {
        // Part A: Graceful /shutdown
        int gracefulPid;
        await using (var companion = await CompanionHarness.StartServeAsync())
        {
            gracefulPid = companion.ProcessId ?? 0;
            Assert.True(gracefulPid > 0);
            var health = await companion.Client.GetHealthAsync();
            Assert.True(health.Ready);

            var snap = ContractValidator.CreateSampleTelemetry();
            await companion.Client.PostTelemetryAsync(snap);
            await companion.Client.PostEventAsync(new FlightEventRequestDto { EventType = "Launch", TelemetrySnapshot = snap });
            await companion.Client.WaitForNewSubtitlesAsync(0, 1, TimeSpan.FromSeconds(45));
            var wavs = await companion.WaitForWavFilesAsync(1, TimeSpan.FromSeconds(15));

            var exitCode = await companion.GracefulShutdownAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(0, exitCode);
            Assert.True(companion.HasExited);

            // Verify WAV handle released
            using var fs = new FileStream(wavs[0], FileMode.Open, FileAccess.Read, FileShare.None);
            Assert.True(fs.Length > 44);
        }

        // Part B: Abrupt parent kill watchdog
        var watchdogResult = await CompanionHarness.RunParentKillWatchdogAsync(
            readyTimeout: TimeSpan.FromSeconds(90),
            watchdogTimeout: TimeSpan.FromSeconds(10));

        Assert.True(
            watchdogResult.CompanionExitedWithinTimeout,
            $"Companion PID {watchdogResult.CompanionPid} did not exit within watchdog window after dummy parent {watchdogResult.DummyParentPid} kill.");

        var remaining = Process.GetProcessesByName("KspMissionControl.Companion");
        Assert.DoesNotContain(remaining, p => p.Id == gracefulPid || p.Id == watchdogResult.CompanionPid);
    }
}
