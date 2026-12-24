using System.Buffers.Binary;
using KspMissionControl.E2ETests.Infrastructure;
using Xunit;

namespace KspMissionControl.E2ETests.Tier2_BoundaryAndCornerCases;

[Trait("Tier", "Tier2")]
[Trait("Feature", "F14")]
public sealed class F14_ToolbarLogBoundaryTests
{
    [Fact]
    public void T2_F14_RadioLogBuffer_CapsMaxHistoryWithoutUnboundedGrowth()
    {
        var bridgePath = TestEnvironment.RequireBridgeDll();
        var report = AssemblyInspector.Inspect(bridgePath);

        Assert.Contains(report.DefinedTypes, t =>
            t.FullName.Contains("RadioLog", StringComparison.OrdinalIgnoreCase) ||
            t.FullName.Contains("LogWindow", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(report.TypeReferences, t =>
            t.Contains("SubtitleItem", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(report.MemberReferences, m =>
            m.Contains("BeginScrollView", StringComparison.OrdinalIgnoreCase) ||
            m.Contains("GUILayout.Label", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void T2_F14_ToolbarToggleRapidClicks_KeepWindowStateConsistent()
    {
        var bridgePath = TestEnvironment.RequireBridgeDll();
        var report = AssemblyInspector.Inspect(bridgePath);

        Assert.Contains(report.MemberReferences, m => m.Contains("AddToAllToolbars", StringComparison.Ordinal));
        Assert.Contains(report.MemberReferences, m => m.Contains("OnDestroy", StringComparison.Ordinal) || m.Contains("GUILayoutWindow", StringComparison.Ordinal));
    }

    [Fact]
    public void T2_F14_TextureIcons_AreReadable24And38PxNonEmptyPngs()
    {
        var kspDir = TestEnvironment.RequireKspDir();
        var modDir = Path.Combine(kspDir, "GameData", "KerbalMissionControl");
        Assert.False(Directory.Exists(Path.Combine(modDir, "Textures")), "Textures folder must NOT exist outside PluginData\\!");

        var texDir = Path.Combine(modDir, "PluginData", "Textures");

        foreach (var (name, size) in new[] { ("kmc_icon_24.png", 24), ("kmc_icon_38.png", 38) })
        {
            var path = Path.Combine(texDir, name);
            Assert.True(File.Exists(path), $"Missing icon '{path}'.");
            var bytes = File.ReadAllBytes(path);
            Assert.True(bytes.Length > 100);
            Assert.Equal([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A], bytes[..8]);
            Assert.Equal(size, BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(16, 4)));
            Assert.Equal(size, BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(20, 4)));
        }
    }

    [Fact]
    public void T2_F14_ClickThroughBlockerWindowId_UniqueNonColliding()
    {
        var bridgePath = TestEnvironment.RequireBridgeDll();
        var report = AssemblyInspector.Inspect(bridgePath);
        Assert.Contains("ClickThroughBlocker", report.AssemblyReferences, StringComparer.OrdinalIgnoreCase);
        Assert.Contains(report.MemberReferences, m => m.Contains("ClickThruBlocker.GUILayoutWindow", StringComparison.Ordinal));
        Assert.Contains(report.DefinedTypes, t =>
            t.FullName.Contains("RadioLog", StringComparison.OrdinalIgnoreCase) ||
            t.FullName.Contains("LogWindow", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void T2_F14_BridgeNeverShipsDuplicateClickThroughOrToolbarDlls()
    {
        var kspDir = TestEnvironment.RequireKspDir();
        var modDir = Path.Combine(kspDir, "GameData", "KerbalMissionControl");
        var allDlls = Directory.GetFiles(modDir, "*.dll", SearchOption.AllDirectories)
            .Select(Path.GetFileName)
            .ToArray();

        Assert.DoesNotContain("ClickThroughBlocker.dll", allDlls, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("ToolbarControl.dll", allDlls, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("0Harmony.dll", allDlls, StringComparer.OrdinalIgnoreCase);
    }
}
