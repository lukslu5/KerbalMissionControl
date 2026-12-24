using System.Diagnostics;
using KspMissionControl.E2ETests.Infrastructure;
using Xunit;

namespace KspMissionControl.E2ETests.Tier1_FeatureCoverage;

[Trait("Tier", "Tier1")]
[Trait("Feature", "F11")]
public sealed class F11_BridgeLifecycleInspectionTests
{
    [Fact]
    public void T1_F11_BridgeAssembly_TargetsNet472AndReferencesKspManaged()
    {
        var bridgePath = TestEnvironment.RequireBridgeDll();
        var report = AssemblyInspector.Inspect(bridgePath);

        Assert.Equal("v4.0.30319", report.MetadataVersion);
        Assert.True(
            report.TargetFramework is null ||
            report.TargetFramework.Contains("v4.7.2", StringComparison.OrdinalIgnoreCase) ||
            report.TargetFramework.Contains("v4.8", StringComparison.OrdinalIgnoreCase) ||
            report.TargetFramework.Contains("netstandard2", StringComparison.OrdinalIgnoreCase),
            $"Bridge TargetFramework '{report.TargetFramework}' is incompatible with KSP Unity Mono.");

        Assert.Contains("Assembly-CSharp", report.AssemblyReferences, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("UnityEngine.CoreModule", report.AssemblyReferences, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("KspMissionControl.Contracts", report.AssemblyReferences, StringComparer.OrdinalIgnoreCase);

        Assert.DoesNotContain(report.AssemblyReferences, r =>
            r.Contains("OpenVINO", StringComparison.OrdinalIgnoreCase) ||
            r.Contains("Sherpa", StringComparison.OrdinalIgnoreCase) ||
            r.Contains("NAudio", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void T1_F11_BridgeAssembly_DeclaresJobObjectKillOnCloseAndShutdown()
    {
        var bridgePath = TestEnvironment.RequireBridgeDll();
        var report = AssemblyInspector.Inspect(bridgePath);

        Assert.Contains(report.PInvokeImports, p => p.Contains("CreateJobObject", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(report.PInvokeImports, p => p.Contains("SetInformationJobObject", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(report.PInvokeImports, p => p.Contains("AssignProcessToJobObject", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(report.UserStrings, s => s.Contains("/shutdown", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void T1_F11_BridgeAssembly_HooksOnApplicationQuitAndDestroy()
    {
        var bridgePath = TestEnvironment.RequireBridgeDll();
        var report = AssemblyInspector.Inspect(bridgePath);

        var monoBehaviours = report.DefinedTypes
            .Where(t => t.BaseType is not null && t.BaseType.Contains("MonoBehaviour", StringComparison.Ordinal))
            .ToArray();
        Assert.NotEmpty(monoBehaviours);

        Assert.Contains(report.DefinedTypes, t =>
            t.Attributes.Any(a => a.Contains("KSPAddon", StringComparison.Ordinal)));

        var allMethods = report.DefinedTypes.SelectMany(t => t.MethodNames).ToArray();
        Assert.Contains(allMethods, m => m.Equals("OnApplicationQuit", StringComparison.Ordinal) || m.Equals("OnDestroy", StringComparison.Ordinal));
    }

    [Fact]
    public void T1_F11_BridgeLauncher_PointsToPluginDataCompanionExe()
    {
        var bridgePath = TestEnvironment.RequireBridgeDll();
        var report = AssemblyInspector.Inspect(bridgePath);

        Assert.Contains(report.TypeReferences, t => t.Contains("System.Diagnostics.Process", StringComparison.Ordinal));
        Assert.Contains(report.UserStrings, s => s.Contains("KspMissionControl.Companion.exe", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(report.UserStrings, s => s.Contains("--serve", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(report.UserStrings, s => s.Contains("--parent-pid", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void T1_F11_LiveKspRun_StartsAndStopsCompanionWithoutOrphans()
    {
        var kspDir = TestEnvironment.RequireKspDir();
        var kspLogPath = Path.Combine(kspDir, "KSP.log");
        Assert.True(File.Exists(kspLogPath), $"KSP.log not found at '{kspLogPath}'.");

        var log = File.ReadAllText(kspLogPath);
        Assert.Contains("KspMissionControl", log, StringComparison.OrdinalIgnoreCase);
        Assert.True(
            log.Contains("Companion", StringComparison.OrdinalIgnoreCase) &&
            (log.Contains("Ready", StringComparison.OrdinalIgnoreCase) ||
             log.Contains("started", StringComparison.OrdinalIgnoreCase) ||
             log.Contains("shutdown", StringComparison.OrdinalIgnoreCase)),
            "KSP.log must record Bridge launching/shutting down Companion during live run.");

        var runningCompanions = Process.GetProcessesByName("KspMissionControl.Companion");
        Assert.Empty(runningCompanions);
    }
}
