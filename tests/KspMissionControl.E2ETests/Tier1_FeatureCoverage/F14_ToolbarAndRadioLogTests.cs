using System.Buffers.Binary;
using KspMissionControl.E2ETests.Infrastructure;
using Xunit;

namespace KspMissionControl.E2ETests.Tier1_FeatureCoverage;

[Trait("Tier", "Tier1")]
[Trait("Feature", "F14")]
public sealed class F14_ToolbarAndRadioLogTests
{
    [Fact]
    [Trait("Category", "SelfCheck")]
    public void T1_F14_AssemblyInspector_SelfCheckExtractsToolbarControlMetadata()
    {
        var kspDir = TestEnvironment.RequireKspDir();
        var toolbarDll = Path.Combine(kspDir, "GameData", "001_ToolbarControl", "Plugins", "ToolbarControl.dll");
        Assert.True(File.Exists(toolbarDll), $"Expected ToolbarControl.dll at '{toolbarDll}'.");

        var report = AssemblyInspector.Inspect(toolbarDll);
        Assert.Equal("ToolbarControl", report.AssemblyName, ignoreCase: true);
        Assert.Contains("Assembly-CSharp", report.AssemblyReferences, StringComparer.OrdinalIgnoreCase);
        Assert.Contains(report.KspAssemblyDependencies, d =>
            d.Name.Equals("ClickThroughBlocker", StringComparison.OrdinalIgnoreCase));
        Assert.NotEmpty(report.DefinedTypes);
        Assert.True(report.UserStrings.Count > 0, "Expected non-empty IL UserStrings from ToolbarControl.dll.");
    }

    [Fact]
    public void T1_F14_BridgeAssembly_DeclaresToolbarAndClickThruDependencies()
    {
        var bridgePath = TestEnvironment.RequireBridgeDll();
        var report = AssemblyInspector.Inspect(bridgePath);

        Assert.Contains("ToolbarControl", report.AssemblyReferences, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("ClickThroughBlocker", report.AssemblyReferences, StringComparer.OrdinalIgnoreCase);
        Assert.Contains(report.KspAssemblyDependencies, d =>
            d.Name.Equals("ToolbarController", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(report.KspAssemblyDependencies, d =>
            d.Name.Equals("ClickThroughBlocker", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void T1_F14_BridgeAssembly_CallsRegisterModAndAddToAllToolbars()
    {
        var bridgePath = TestEnvironment.RequireBridgeDll();
        var report = AssemblyInspector.Inspect(bridgePath);

        Assert.Contains(report.MemberReferences, m => m.Contains("RegisterMod", StringComparison.Ordinal));
        Assert.Contains(report.MemberReferences, m => m.Contains("AddToAllToolbars", StringComparison.Ordinal));
        Assert.Contains(report.MemberReferences, m => m.Contains("GUILayoutWindow", StringComparison.Ordinal));
    }

    [Fact]
    public void T1_F14_InstallTextures_ProvidesValidPngIconsAndZeroBadDds()
    {
        var kspDir = TestEnvironment.RequireKspDir();
        var modDir = Path.Combine(kspDir, "GameData", "KerbalMissionControl");
        Assert.False(Directory.Exists(Path.Combine(modDir, "Textures")), "Textures folder must NOT exist outside PluginData\\!");

        var texDir = Path.Combine(modDir, "PluginData", "Textures");
        Assert.True(Directory.Exists(texDir), $"Textures folder missing at '{texDir}'.");
        Assert.Empty(Directory.GetFiles(texDir, "*.dds", SearchOption.AllDirectories));

        var icon38 = Path.Combine(texDir, "kmc_icon_38.png");
        var icon24 = Path.Combine(texDir, "kmc_icon_24.png");
        Assert.True(File.Exists(icon38), "Missing kmc_icon_38.png");
        Assert.True(File.Exists(icon24), "Missing kmc_icon_24.png");

        AssertValidPngDimensions(icon38, 38, 38);
        AssertValidPngDimensions(icon24, 24, 24);
    }

    [Fact]
    public async Task T1_F14_ChatterPoll_RetainsOrderedHistoryForRadioLog()
    {
        await using var companion = await CompanionHarness.StartServeAsync();
        var snap = ContractValidator.CreateSampleTelemetry();
        await companion.Client.PostTelemetryAsync(snap);

        await companion.Client.PostEventAsync(new FlightEventRequestDto { EventType = "Launch", TelemetrySnapshot = snap });
        await Task.Delay(3200);
        await companion.Client.PostEventAsync(new FlightEventRequestDto { EventType = "MaxQ", TelemetrySnapshot = snap });

        await companion.Client.WaitForNewSubtitlesAsync(0, 2, TimeSpan.FromSeconds(60));
        var fullHistory = await companion.Client.PollChatterAsync(0);
        Assert.True(fullHistory.Items.Length >= 2);
        for (int i = 1; i < fullHistory.Items.Length; i++)
        {
            Assert.True(fullHistory.Items[i].Id > fullHistory.Items[i - 1].Id);
        }
    }

    [Fact]
    public void T1_F14_LiveKspLog_ShowsCleanToolbarAndModCoexistence()
    {
        var kspDir = TestEnvironment.RequireKspDir();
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
    }

    private static void AssertValidPngDimensions(string pngPath, int expectedW, int expectedH)
    {
        var bytes = File.ReadAllBytes(pngPath);
        Assert.True(bytes.Length >= 24);
        Assert.Equal([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A], bytes[..8]);
        int w = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(16, 4));
        int h = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(20, 4));
        Assert.Equal(expectedW, w);
        Assert.Equal(expectedH, h);
    }
}
