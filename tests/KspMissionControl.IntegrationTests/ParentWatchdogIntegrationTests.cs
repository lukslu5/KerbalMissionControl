using System;
using System.Diagnostics;
using System.Threading;
using KspMissionControl.Companion.Server;
using Xunit;

namespace KspMissionControl.IntegrationTests;

public sealed class ParentWatchdogIntegrationTests
{
    [Fact]
    public void NonExistentOrZeroParentPid_ValidateAndStartReturnsFalseImmediately()
    {
        int calls = 0;
        using var zeroWatchdog = new ParentWatchdog(0, () => Interlocked.Increment(ref calls));
        Assert.False(zeroWatchdog.ValidateAndStart());

        using var negativeWatchdog = new ParentWatchdog(-42, () => Interlocked.Increment(ref calls));
        Assert.False(negativeWatchdog.ValidateAndStart());

        var sw = Stopwatch.StartNew();
        using var missingWatchdog = new ParentWatchdog(9_999_999, () => Interlocked.Increment(ref calls));
        Assert.False(missingWatchdog.ValidateAndStart());
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(1), $"Expected fast validation, took {sw.Elapsed}");
        Assert.Equal(0, calls);
    }

    [Fact]
    public void ExitedProcess_ValidateAndStartReturnsFalseImmediately()
    {
        using var proc = Process.Start(new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = "/c exit 0",
            UseShellExecute = false,
            CreateNoWindow = true
        })!;
        proc.WaitForExit(5000);

        int calls = 0;
        using var watchdog = new ParentWatchdog(proc.Id, () => Interlocked.Increment(ref calls));
        Assert.False(watchdog.ValidateAndStart());
        Assert.Equal(0, calls);
    }

    [Fact]
    public void LiveChildProcessKilled_WatchdogTriggersCallbackOnceWithinTwoSeconds()
    {
        using var dummyParent = Process.Start(new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = "-NoProfile -Command \"Start-Sleep -Seconds 30\"",
            UseShellExecute = false,
            CreateNoWindow = true
        })!;

        try
        {
            var exitedSignal = new ManualResetEventSlim(false);
            int triggerCount = 0;

            using var watchdog = new ParentWatchdog(
                dummyParent.Id,
                () =>
                {
                    Interlocked.Increment(ref triggerCount);
                    exitedSignal.Set();
                },
                pollInterval: TimeSpan.FromMilliseconds(150));

            Assert.True(watchdog.ValidateAndStart());
            Assert.False(exitedSignal.IsSet);

            var sw = Stopwatch.StartNew();
            dummyParent.Kill(entireProcessTree: true);
            dummyParent.WaitForExit(5000);

            bool detected = exitedSignal.Wait(TimeSpan.FromSeconds(2));
            sw.Stop();

            Assert.True(detected, $"Watchdog did not detect killed parent PID {dummyParent.Id} within 2s.");
            Thread.Sleep(250);
            Assert.Equal(1, Volatile.Read(ref triggerCount));
        }
        finally
        {
            if (!dummyParent.HasExited)
            {
                try { dummyParent.Kill(entireProcessTree: true); } catch { }
            }
        }
    }
}
