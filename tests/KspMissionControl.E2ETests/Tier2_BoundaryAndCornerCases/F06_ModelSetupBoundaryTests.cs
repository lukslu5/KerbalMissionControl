using KspMissionControl.E2ETests.Infrastructure;
using Xunit;

namespace KspMissionControl.E2ETests.Tier2_BoundaryAndCornerCases;

[Trait("Tier", "Tier2")]
[Trait("Feature", "F06")]
public sealed class F06_ModelSetupBoundaryTests
{
    [Fact]
    public async Task T2_F06_CorruptLlmBinFile_DetectedAndRepairedBySetup()
    {
        var sourceModels = TestEnvironment.RequireModelsDir();
        var scratch = TestEnvironment.CreateRunScratchDir("corrupt_llm");
        try
        {
            var copyModels = Path.Combine(scratch, "models");
            CopyDirectory(sourceModels, copyModels);

            var binFile = Directory.GetFiles(copyModels, "openvino_model.bin", SearchOption.AllDirectories).First();
            long originalLen = new FileInfo(binFile).Length;
            await File.WriteAllBytesAsync(binFile, new byte[1024]); // corrupt truncate

            var failTest = await CompanionHarness.RunCliAsync(
                ["--self-test-npu", "--models-dir", copyModels, "--cache-dir", Path.Combine(scratch, "cache")],
                TimeSpan.FromSeconds(45));
            Assert.NotEqual(0, failTest.ExitCode);

            var repair = await CompanionHarness.RunCliAsync(
                ["--setup", "--models-dir", copyModels],
                TimeSpan.FromMinutes(10));
            Assert.Equal(0, repair.ExitCode);
            Assert.True(new FileInfo(binFile).Length >= originalLen * 0.9,
                $"Expected --setup to restore corrupt openvino_model.bin (was 1024 B, now {new FileInfo(binFile).Length} B).");
        }
        finally
        {
            await TestEnvironment.DeleteDirectoryRecursiveAsync(scratch);
        }
    }

    [Fact]
    public async Task T2_F06_MissingSinglePiperOnnxVoice_DetectedAndRepairedBySetup()
    {
        var sourceModels = TestEnvironment.RequireModelsDir();
        var scratch = TestEnvironment.CreateRunScratchDir("missing_piper");
        try
        {
            var copyModels = Path.Combine(scratch, "models");
            CopyDirectory(sourceModels, copyModels);

            var onnx = Directory.GetFiles(copyModels, "*.onnx", SearchOption.AllDirectories).First();
            long originalSize = new FileInfo(onnx).Length;
            File.Delete(onnx);

            var repair = await CompanionHarness.RunCliAsync(
                ["--setup", "--models-dir", copyModels],
                TimeSpan.FromMinutes(10));
            Assert.Equal(0, repair.ExitCode);
            Assert.True(File.Exists(onnx), $"--setup did not restore deleted Piper voice '{onnx}'.");
            Assert.True(new FileInfo(onnx).Length >= originalSize * 0.9);
        }
        finally
        {
            await TestEnvironment.DeleteDirectoryRecursiveAsync(scratch);
        }
    }

    [Fact]
    public async Task T2_F06_MissingEspeakNgData_DetectedBeforeSynthesisCrash()
    {
        var sourceModels = TestEnvironment.RequireModelsDir();
        var scratch = TestEnvironment.CreateRunScratchDir("missing_espeak");
        try
        {
            var copyModels = Path.Combine(scratch, "models");
            CopyDirectory(sourceModels, copyModels);

            foreach (var dir in Directory.GetDirectories(copyModels, "espeak-ng-data", SearchOption.AllDirectories))
                await TestEnvironment.DeleteDirectoryRecursiveAsync(dir);

            var res = await CompanionHarness.RunCliAsync(
                ["--self-test-npu", "--models-dir", copyModels, "--cache-dir", Path.Combine(scratch, "cache")],
                TimeSpan.FromSeconds(45));

            // Must fail cleanly (non-zero, non-AV 0xC0000005) with actionable diagnostic output
            Assert.NotEqual(0, res.ExitCode);
            Assert.NotEqual(-1073741819, res.ExitCode);
            var combined = res.Stdout + "\n" + res.Stderr;
            Assert.True(
                combined.Contains("espeak", StringComparison.OrdinalIgnoreCase) ||
                combined.Contains("tts", StringComparison.OrdinalIgnoreCase) ||
                combined.Contains("model", StringComparison.OrdinalIgnoreCase),
                $"Expected actionable diagnostic mentioning missing TTS/espeak data, got:\n{combined}");
        }
        finally
        {
            await TestEnvironment.DeleteDirectoryRecursiveAsync(scratch);
        }
    }

    [Fact]
    public async Task T2_F06_ServeWithEmptyModelsDir_ExitsCleanlyWithActionableError()
    {
        var scratch = TestEnvironment.CreateRunScratchDir("empty_models");
        try
        {
            var emptyModels = Path.Combine(scratch, "empty_models");
            var cacheDir = Path.Combine(scratch, "cache");
            var wavDir = Path.Combine(scratch, "wav");
            Directory.CreateDirectory(emptyModels);
            Directory.CreateDirectory(cacheDir);
            Directory.CreateDirectory(wavDir);

            var port = CompanionHarness.AllocateFreeLoopbackPort();
            var res = await CompanionHarness.RunCliAsync(
                ["--serve", "--port", port.ToString(), "--parent-pid", Environment.ProcessId.ToString(), "--models-dir", emptyModels, "--cache-dir", cacheDir, "--wav-out-dir", wavDir, "--no-audio-device"],
                TimeSpan.FromSeconds(30));

            Assert.NotEqual(0, res.ExitCode);
            Assert.NotEqual(-1073741819, res.ExitCode);
            var combined = res.Stdout + "\n" + res.Stderr;
            Assert.True(
                combined.Contains("model", StringComparison.OrdinalIgnoreCase) ||
                combined.Contains("setup", StringComparison.OrdinalIgnoreCase),
                $"Expected actionable missing-model error message, got:\n{combined}");
        }
        finally
        {
            await TestEnvironment.DeleteDirectoryRecursiveAsync(scratch);
        }
    }

    [Fact]
    public async Task T2_F06_RelativeAndSpacedModelsDirPath_ResolvesCorrectly()
    {
        var sourceModels = TestEnvironment.RequireModelsDir();
        var scratch = TestEnvironment.CreateRunScratchDir("spaced_models");
        try
        {
            var spacedDir = Path.Combine(scratch, "My Models Folder");
            CopyDirectory(sourceModels, spacedDir);
            var cacheDir = Path.Combine(scratch, "My Cache Folder");
            Directory.CreateDirectory(cacheDir);

            var res = await CompanionHarness.RunCliAsync(
                ["--self-test-npu", "--models-dir", spacedDir, "--cache-dir", cacheDir],
                TimeSpan.FromMinutes(3));

            Assert.Equal(0, res.ExitCode);
        }
        finally
        {
            await TestEnvironment.DeleteDirectoryRecursiveAsync(scratch);
        }
    }

    private static void CopyDirectory(string sourceDir, string destDir)
    {
        Directory.CreateDirectory(destDir);
        foreach (var file in Directory.GetFiles(sourceDir))
            File.Copy(file, Path.Combine(destDir, Path.GetFileName(file)), overwrite: true);
        foreach (var dir in Directory.GetDirectories(sourceDir))
            CopyDirectory(dir, Path.Combine(destDir, Path.GetFileName(dir)));
    }
}
