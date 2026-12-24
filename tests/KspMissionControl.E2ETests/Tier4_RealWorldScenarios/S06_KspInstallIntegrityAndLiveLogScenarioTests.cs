using System.Diagnostics;
using KspMissionControl.E2ETests.Infrastructure;
using Xunit;

namespace KspMissionControl.E2ETests.Tier4_RealWorldScenarios;

[Trait("Tier", "Tier4")]
[Trait("Feature", "F16")]
public sealed class S06_KspInstallIntegrityAndLiveLogScenarioTests
{
    [Fact]
    public void T4_S06_KspInstallAndLiveRun_VerifiedLayoutModCoexistenceAndProtectedZeroDiff()
    {
        var kspDir = TestEnvironment.RequireKspDir();
        var modDir = Path.Combine(kspDir, "GameData", "KerbalMissionControl");
        var bridgeDll = Path.Combine(modDir, "Plugins", "KspMissionControl.Bridge.dll");
        var contractsDll = Path.Combine(modDir, "Plugins", "KspMissionControl.Contracts.dll");
        var companionExe = Path.Combine(modDir, "PluginData", "Companion", "KspMissionControl.Companion.exe");

        // 1. Install layout & isolated PluginData\Companion + PluginData\Textures
        Assert.True(File.Exists(bridgeDll), $"Missing Bridge DLL at '{bridgeDll}'.");
        Assert.True(File.Exists(contractsDll), $"Missing Contracts DLL at '{contractsDll}'.");
        Assert.True(File.Exists(companionExe), $"Missing Companion EXE at '{companionExe}'.");
        Assert.True(File.Exists(Path.Combine(modDir, "PluginData", "Textures", "kmc_icon_24.png")));
        Assert.True(File.Exists(Path.Combine(modDir, "PluginData", "Textures", "kmc_icon_38.png")));
        Assert.False(Directory.Exists(Path.Combine(modDir, "Textures")), "Textures must NOT sit outside PluginData\\!");

        // 2. Zero duplicate BCL/KSP/Mod DLLs
        var managedDir = Path.Combine(kspDir, "KSP_x64_Data", "Managed");
        Assert.Empty(AssemblyInspector.FindDuplicateSystemOrModDlls(modDir, managedDir));

        // 3. Legacy Chatterer completely removed
        Assert.False(Directory.Exists(Path.Combine(kspDir, "GameData", "Chatterer")));

        // 4. Protected folders SHA256 zero-diff
        ProtectedBaselineVerifier.AssertClean(kspDir, TestEnvironment.RequireBaselineJson());

        // 5. Live KSP.log verification
        var logPath = Path.Combine(kspDir, "KSP.log");
        Assert.True(File.Exists(logPath), $"Missing KSP.log at '{logPath}'.");
        var log = File.ReadAllText(logPath);

        Assert.Contains("KerbalMissionControl", log, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("001_ToolbarControl", log, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("000_ClickThroughBlocker", log, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("000_Harmony", log, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ModuleManager", log, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ZTheme", log, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("HUDReplacer", log, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ReflectionTypeLoadException", log, StringComparison.OrdinalIgnoreCase);

        var kmcExceptions = File.ReadAllLines(logPath).Where(l =>
            l.Contains("KspMissionControl", StringComparison.OrdinalIgnoreCase) &&
            (l.Contains("[EXC", StringComparison.OrdinalIgnoreCase) ||
             l.Contains("NullReferenceException", StringComparison.OrdinalIgnoreCase) ||
             l.Contains("ADDON BINDER", StringComparison.OrdinalIgnoreCase))).ToArray();
        Assert.Empty(kmcExceptions);

        // 6. Zero orphaned companion processes
        Assert.Empty(Process.GetProcessesByName("KspMissionControl.Companion"));
    }
}
