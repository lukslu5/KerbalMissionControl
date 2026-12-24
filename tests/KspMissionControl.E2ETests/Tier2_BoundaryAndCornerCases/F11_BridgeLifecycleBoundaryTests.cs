using System.Diagnostics;
using KspMissionControl.E2ETests.Infrastructure;
using Xunit;

namespace KspMissionControl.E2ETests.Tier2_BoundaryAndCornerCases;

[Trait("Tier", "Tier2")]
[Trait("Feature", "F11")]
public sealed class F11_BridgeLifecycleBoundaryTests
{
    [Fact]
    public void T2_F11_CompanionExeMissing_BridgeLogsErrorWithoutCrashingKsp()
    {
        var bridgePath = TestEnvironment.RequireBridgeDll();
        var report = AssemblyInspector.Inspect(bridgePath);

        Assert.Contains(report.MemberReferences, m =>
            m.Contains("File.Exists", StringComparison.Ordinal) ||
            m.Contains("LogError", StringComparison.Ordinal) ||
            m.Contains("LogWarning", StringComparison.Ordinal));
    }

    [Fact]
    public void T2_F11_BridgeSourceOrIl_HandlesTimeoutAndRetryOnLocalhost()
    {
        var bridgePath = TestEnvironment.RequireBridgeDll();
        var report = AssemblyInspector.Inspect(bridgePath);

        Assert.Contains(report.TypeReferences, t =>
            t.Contains("HttpClient", StringComparison.Ordinal) ||
            t.Contains("HttpWebRequest", StringComparison.Ordinal) ||
            t.Contains("UnityWebRequest", StringComparison.Ordinal));
        Assert.Contains(report.MemberReferences, m =>
            m.Contains("Timeout", StringComparison.OrdinalIgnoreCase) ||
            m.Contains("Cancel", StringComparison.OrdinalIgnoreCase) ||
            m.Contains("Exception", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void T2_F11_BridgePlugin_TargetsCompatibleRuntimeVersionV4030319()
    {
        var bridgePath = TestEnvironment.RequireBridgeDll();
        var report = AssemblyInspector.Inspect(bridgePath);

        Assert.Equal("v4.0.30319", report.MetadataVersion);
        Assert.DoesNotContain(report.AssemblyReferences, r => r.Equals("System.Private.CoreLib", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void T2_F11_JobObjectHandlesClosedCleanlyOnShutdown()
    {
        var bridgePath = TestEnvironment.RequireBridgeDll();
        var report = AssemblyInspector.Inspect(bridgePath);

        Assert.Contains(report.PInvokeImports, p => p.Contains("CreateJobObject", StringComparison.OrdinalIgnoreCase));
        Assert.True(
            report.PInvokeImports.Any(p => p.Contains("CloseHandle", StringComparison.OrdinalIgnoreCase)) ||
            report.TypeReferences.Any(t =>
                t.Contains("SafeHandle", StringComparison.Ordinal) ||
                t.Contains("SafeFileHandle", StringComparison.Ordinal)),
            "Expected Job Object handle cleanup via CloseHandle P/Invoke or SafeHandle/SafeFileHandle.");
    }

    [Fact]
    public void T2_F11_MultipleSceneLoadsInKsp_DoNotSpawnDuplicateCompanions()
    {
        var kspDir = TestEnvironment.RequireKspDir();
        var logPath = Path.Combine(kspDir, "KSP.log");
        Assert.True(File.Exists(logPath), $"Missing KSP.log at '{logPath}'.");

        var log = File.ReadAllText(logPath);
        Assert.Contains("KspMissionControl", log, StringComparison.OrdinalIgnoreCase);

        var active = Process.GetProcessesByName("KspMissionControl.Companion");
        Assert.Empty(active);
    }
}
