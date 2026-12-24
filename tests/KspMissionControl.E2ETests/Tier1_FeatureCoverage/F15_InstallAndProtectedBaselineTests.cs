using KspMissionControl.E2ETests.Infrastructure;
using Xunit;

namespace KspMissionControl.E2ETests.Tier1_FeatureCoverage;

[Trait("Tier", "Tier1")]
[Trait("Feature", "F15")]
public sealed class F15_InstallAndProtectedBaselineTests
{
    [Fact]
    [Trait("Category", "SelfCheck")]
    public void T1_F15_ProtectedBaselineJson_IsValidAndCovers1212Files()
    {
        var jsonPath = TestEnvironment.RequireBaselineJson();
        var entries = ProtectedBaselineVerifier.LoadBaseline(jsonPath);

        Assert.Equal(1260, entries.Count);
        Assert.Equal(143, entries.Count(e => e.Group == "saves"));
        Assert.Equal(179, entries.Count(e => e.Group == ".retooled"));
        Assert.Equal(938, entries.Count(e => e.Group == @"PluginData\TextureCache"));
        Assert.All(entries, e =>
        {
            Assert.False(string.IsNullOrWhiteSpace(e.RelativePath));
            Assert.Equal(64, e.Sha256.Length);
        });
    }

    [Fact]
    [Trait("Category", "SelfCheck")]
    public void T1_F15_ProtectedFolders_MatchBaselineSha256ZeroDiff()
    {
        var kspDir = TestEnvironment.RequireKspDir();
        var jsonPath = TestEnvironment.RequireBaselineJson();
        ProtectedBaselineVerifier.AssertClean(kspDir, jsonPath);
    }

    [Fact]
    public void T1_F15_GameDataLayout_IsolatesCompanionInsidePluginData()
    {
        var kspDir = TestEnvironment.RequireKspDir();
        var modDir = Path.Combine(kspDir, "GameData", "KerbalMissionControl");
        Assert.True(Directory.Exists(modDir), $"Mod folder missing: '{modDir}'.");

        var bridgeDll = Path.Combine(modDir, "Plugins", "KspMissionControl.Bridge.dll");
        var contractsDll = Path.Combine(modDir, "Plugins", "KspMissionControl.Contracts.dll");
        var companionExe = Path.Combine(modDir, "PluginData", "Companion", "KspMissionControl.Companion.exe");
        var icon38 = Path.Combine(modDir, "PluginData", "Textures", "kmc_icon_38.png");
        var icon24 = Path.Combine(modDir, "PluginData", "Textures", "kmc_icon_24.png");

        Assert.True(File.Exists(bridgeDll), $"Missing Bridge DLL at '{bridgeDll}'.");
        Assert.True(File.Exists(contractsDll), $"Missing Contracts DLL at '{contractsDll}'.");
        Assert.True(File.Exists(companionExe), $"Missing isolated Companion EXE at '{companionExe}'.");
        Assert.True(File.Exists(icon38), $"Missing isolated icon at '{icon38}'.");
        Assert.True(File.Exists(icon24), $"Missing isolated icon at '{icon24}'.");
        Assert.False(Directory.Exists(Path.Combine(modDir, "Companion")), "Companion must NOT sit outside PluginData\\!");
        Assert.False(Directory.Exists(Path.Combine(modDir, "Textures")), "Textures must NOT sit outside PluginData\\!");
    }

    [Fact]
    public void T1_F15_GameDataPlugins_ContainsZeroDuplicateBclOrNativeDlls()
    {
        var kspDir = TestEnvironment.RequireKspDir();
        var modDir = Path.Combine(kspDir, "GameData", "KerbalMissionControl");
        var managedDir = Path.Combine(kspDir, "KSP_x64_Data", "Managed");

        var duplicates = AssemblyInspector.FindDuplicateSystemOrModDlls(modDir, managedDir);
        Assert.Empty(duplicates);
    }

    [Fact]
    public void T1_F15_GameDataChatterer_IsCompletelyRemoved()
    {
        var kspDir = TestEnvironment.RequireKspDir();
        var chattererDir = Path.Combine(kspDir, "GameData", "Chatterer");
        Assert.False(Directory.Exists(chattererDir), $"Legacy Chatterer still exists at '{chattererDir}'.");
    }

    [Fact]
    public void T1_F15_KspLog_ShowsZeroAssemblyLoaderOrTextureCompressionErrorsFromKmc()
    {
        var kspDir = TestEnvironment.RequireKspDir();
        var logPath = Path.Combine(kspDir, "KSP.log");
        Assert.True(File.Exists(logPath), $"Missing KSP.log at '{logPath}'.");

        var lines = File.ReadAllLines(logPath);
        Assert.Contains(lines, l => l.Contains("KspMissionControl.Bridge", StringComparison.OrdinalIgnoreCase));

        var badLines = lines.Where(l =>
            l.Contains("KerbalMissionControl", StringComparison.OrdinalIgnoreCase) &&
            (l.Contains("ADDON BINDER", StringComparison.OrdinalIgnoreCase) ||
             l.Contains("not a multiple of 4x4", StringComparison.OrdinalIgnoreCase) ||
             l.Contains("ReflectionTypeLoadException", StringComparison.OrdinalIgnoreCase))).ToArray();

        Assert.Empty(badLines);
    }
}
