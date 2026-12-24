using System.Net;
using System.Net.Sockets;
using KspMissionControl.E2ETests.Infrastructure;
using Xunit;

namespace KspMissionControl.E2ETests.Tier2_BoundaryAndCornerCases;

[Trait("Tier", "Tier2")]
[Trait("Feature", "F10")]
public sealed class F10_ServerWatchdogBoundaryTests
{
    [Fact]
    public async Task T2_F10_PortAlreadyInUse_FailsCleanlyWithNonZeroExit()
    {
        var modelsDir = TestEnvironment.RequireModelsDir();
        var scratch = TestEnvironment.CreateRunScratchDir("port_conflict");
        using var occupied = new TcpListener(IPAddress.Loopback, 0);
        occupied.Start();
        int busyPort = ((IPEndPoint)occupied.LocalEndpoint).Port;

        try
        {
            var res = await CompanionHarness.RunCliAsync(
                ["--serve", "--port", busyPort.ToString(), "--parent-pid", Environment.ProcessId.ToString(), "--models-dir", modelsDir, "--cache-dir", Path.Combine(scratch, "cache"), "--wav-out-dir", Path.Combine(scratch, "wav"), "--no-audio-device"],
                TimeSpan.FromSeconds(45));

            Assert.NotEqual(0, res.ExitCode);
            Assert.NotEqual(-1073741819, res.ExitCode);
        }
        finally
        {
            occupied.Stop();
            await TestEnvironment.DeleteDirectoryRecursiveAsync(scratch);
        }
    }

    [Fact]
    public async Task T2_F10_InvalidParentPidNonExistent_ExitsPromptlyWithoutHang()
    {
        var modelsDir = TestEnvironment.RequireModelsDir();
        var scratch = TestEnvironment.CreateRunScratchDir("dead_ppid");
        try
        {
            int port = CompanionHarness.AllocateFreeLoopbackPort();
            var res = await CompanionHarness.RunCliAsync(
                ["--serve", "--port", port.ToString(), "--parent-pid", "9999999", "--models-dir", modelsDir, "--cache-dir", Path.Combine(scratch, "cache"), "--wav-out-dir", Path.Combine(scratch, "wav"), "--no-audio-device"],
                TimeSpan.FromSeconds(30));

            Assert.True(res.Elapsed < TimeSpan.FromSeconds(10), $"Companion hung with dead --parent-pid: {res.Elapsed.TotalSeconds:F1}s");
            Assert.True(res.ExitCode is 0 or 1, $"Expected clean non-crash exit code (0 or 1) for dead --parent-pid, got {res.ExitCode}.\nSTDOUT:\n{res.Stdout}\nSTDERR:\n{res.Stderr}");
        }
        finally
        {
            await TestEnvironment.DeleteDirectoryRecursiveAsync(scratch);
        }
    }

    [Fact]
    public async Task T2_F10_UnknownHttpRoute_Returns404Not500()
    {
        await using var companion = await CompanionHarness.StartServeAsync();
        var (status, _) = await companion.Client.GetRawAsync("/nonexistent/route");
        Assert.Equal(HttpStatusCode.NotFound, status);
    }

    [Fact]
    public async Task T2_F10_ConcurrentTelemetryPollAndConfig_ZeroDeadlocks()
    {
        await using var companion = await CompanionHarness.StartServeAsync();
        var tasks = new List<Task>();
        for (int i = 0; i < 15; i++)
        {
            int idx = i;
            tasks.Add(companion.Client.PostTelemetryAsync(ContractValidator.CreateSampleTelemetry(altitudeM: 1000 + idx * 100)));
            tasks.Add(companion.Client.PollChatterAsync(0));
            tasks.Add(companion.Client.PostConfigAsync(new CompanionConfigUpdateDto
            {
                Language = idx % 2 == 0 ? "de" : "en",
                IdleChatterEnabled = false
            }));
        }

        await Task.WhenAll(tasks);
        var health = await companion.Client.GetHealthAsync();
        Assert.True(health.Ready);
    }

    [Fact]
    public async Task T2_F10_DuplicateShutdownCalls_IdempotentCleanExit()
    {
        await using var companion = await CompanionHarness.StartServeAsync();
        var t1 = companion.Client.PostShutdownAsync();
        var t2 = companion.Client.PostRawAsync("/shutdown", "{}");

        var status1 = await t1;
        Assert.Equal(HttpStatusCode.OK, status1);
        try { await t2; } catch (HttpRequestException) { /* expected if server closed listener immediately */ }

        await Task.Delay(1000);
        Assert.True(companion.HasExited);
    }
}
