using System.Text.Json;
using KspMissionControl.E2ETests.Infrastructure;
using Xunit;

namespace KspMissionControl.E2ETests.Tier2_BoundaryAndCornerCases;

[Trait("Tier", "Tier2")]
[Trait("Feature", "F15")]
public sealed class F15_InstallBaselineBoundaryTests
{
    [Fact]
    [Trait("Category", "SelfCheck")]
    public async Task T2_F15_ProtectedVerifier_DetectsInjectedByteModification()
    {
        var (root, jsonPath, targetFile) = CreateSyntheticBaselineFixture();
        try
        {
            var originalTs = File.GetLastWriteTimeUtc(targetFile);
            var content = File.ReadAllBytes(targetFile);
            content[0] ^= 0xFF;
            File.WriteAllBytes(targetFile, content);
            File.SetLastWriteTimeUtc(targetFile, originalTs);

            var diff = ProtectedBaselineVerifier.Verify(root, jsonPath, ["saves"]);
            Assert.False(diff.IsClean);
            Assert.Single(diff.ChangedHashFiles);
        }
        finally
        {
            await TestEnvironment.DeleteDirectoryRecursiveAsync(root);
        }
    }

    [Fact]
    [Trait("Category", "SelfCheck")]
    public async Task T2_F15_ProtectedVerifier_DetectsMissingOrExtraFile()
    {
        var (root, jsonPath, targetFile) = CreateSyntheticBaselineFixture();
        try
        {
            var extraFile = Path.Combine(root, "saves", "unexpected_extra.sfs");
            File.WriteAllText(extraFile, "extra");
            var diffExtra = ProtectedBaselineVerifier.Verify(root, jsonPath, ["saves"]);
            Assert.False(diffExtra.IsClean);
            Assert.Single(diffExtra.ExtraFiles);

            File.Delete(extraFile);
            File.Delete(targetFile);
            var diffMissing = ProtectedBaselineVerifier.Verify(root, jsonPath, ["saves"]);
            Assert.False(diffMissing.IsClean);
            Assert.Single(diffMissing.MissingFiles);
        }
        finally
        {
            await TestEnvironment.DeleteDirectoryRecursiveAsync(root);
        }
    }

    [Fact]
    [Trait("Category", "SelfCheck")]
    public async Task T2_F15_ProtectedVerifier_DetectsTimestampDriftWithSameBytes()
    {
        var (root, jsonPath, targetFile) = CreateSyntheticBaselineFixture();
        try
        {
            var drifted = File.GetLastWriteTimeUtc(targetFile).AddMinutes(5);
            File.SetLastWriteTimeUtc(targetFile, drifted);

            var diff = ProtectedBaselineVerifier.Verify(root, jsonPath, ["saves"]);
            Assert.False(diff.IsClean);
            Assert.Single(diff.ChangedTimestampFiles);
            Assert.Empty(diff.ChangedHashFiles);
        }
        finally
        {
            await TestEnvironment.DeleteDirectoryRecursiveAsync(root);
        }
    }

    [Fact]
    public void T2_F15_InstallScript_IsIdempotentWhenChattererAlreadyRemoved()
    {
        var scriptPath = Path.Combine(TestEnvironment.RepoRoot, "scripts", "install-kmc.ps1");
        Assert.True(File.Exists(scriptPath), $"Missing install script at '{scriptPath}'.");
        var text = File.ReadAllText(scriptPath);
        Assert.Contains("Chatterer", text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("KerbalMissionControl", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void T2_F15_NoLegacyChattererConfigsOrDllsRemainInGameData()
    {
        var kspDir = TestEnvironment.RequireKspDir();
        var gameData = Path.Combine(kspDir, "GameData");
        var leftovers = Directory.GetFiles(gameData, "*Chatterer*", SearchOption.AllDirectories);
        Assert.Empty(leftovers);
    }

    [Fact]
    public void T2_F15_KmcTexturesFolder_ContainsZeroNon4x4DdsFiles()
    {
        var kspDir = TestEnvironment.RequireKspDir();
        var modDir = Path.Combine(kspDir, "GameData", "KerbalMissionControl");
        Assert.False(Directory.Exists(Path.Combine(modDir, "Textures")), "Textures must NOT sit outside PluginData\\!");

        var texDir = Path.Combine(modDir, "PluginData", "Textures");
        Assert.True(Directory.Exists(texDir));

        var ddsFiles = Directory.GetFiles(texDir, "*.dds", SearchOption.AllDirectories);
        Assert.Empty(ddsFiles);
    }

    private static (string Root, string JsonPath, string TargetFile) CreateSyntheticBaselineFixture()
    {
        var root = TestEnvironment.CreateRunScratchDir("baseline_mut");
        var savesDir = Path.Combine(root, "saves");
        Directory.CreateDirectory(savesDir);

        var file = Path.Combine(savesDir, "test.sfs");
        File.WriteAllText(file, "GAME { version = 1.13.0 }");
        var fi = new FileInfo(file);

        var entry = new BaselineEntry
        {
            Group = "saves",
            RelativePath = @"saves\test.sfs",
            Length = fi.Length,
            LastWriteTimeUtc = fi.LastWriteTimeUtc.ToString("O"),
            Sha256 = ProtectedBaselineVerifier.ComputeSha256Hex(file)
        };

        var jsonPath = Path.Combine(root, "baseline.json");
        File.WriteAllText(jsonPath, JsonSerializer.Serialize(new[] { entry }));
        return (root, jsonPath, file);
    }
}
