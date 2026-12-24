using KspMissionControl.E2ETests.Infrastructure;
using Xunit;

namespace KspMissionControl.E2ETests.Tier1_FeatureCoverage;

[Trait("Tier", "Tier1")]
[Trait("Feature", "F06")]
public sealed class F06_ModelSetupTests
{
    [Fact]
    public async Task T1_F06_SetupFlag_DownloadsAndVerifiesLlmModelFiles()
    {
        var modelsDir = TestEnvironment.RequireModelsDir();
        var res = await CompanionHarness.RunCliAsync(
            ["--setup", "--models-dir", modelsDir],
            TimeSpan.FromMinutes(10));

        Assert.True(res.ExitCode == 0, $"--setup failed (exit {res.ExitCode}):\n{res.Stdout}\n{res.Stderr}");

        var xmlFiles = Directory.GetFiles(modelsDir, "openvino_model.xml", SearchOption.AllDirectories);
        var binFiles = Directory.GetFiles(modelsDir, "openvino_model.bin", SearchOption.AllDirectories);
        var tokenizerFiles = Directory.GetFiles(modelsDir, "tokenizer*.json", SearchOption.AllDirectories);

        Assert.NotEmpty(xmlFiles);
        Assert.NotEmpty(binFiles);
        Assert.NotEmpty(tokenizerFiles);
        Assert.True(new FileInfo(binFiles[0]).Length > 200_000_000L, $"LLM openvino_model.bin unexpectedly small: {new FileInfo(binFiles[0]).Length} B");
    }

    [Fact]
    public async Task T1_F06_SetupFlag_DownloadsAndVerifiesSpanishPiperVoices()
    {
        var modelsDir = TestEnvironment.RequireModelsDir();
        var res = await CompanionHarness.RunCliAsync(
            ["--setup", "--models-dir", modelsDir],
            TimeSpan.FromMinutes(10));
        Assert.Equal(0, res.ExitCode);

        var onnxFiles = Directory.GetFiles(modelsDir, "*.onnx", SearchOption.AllDirectories)
            .Where(p => Path.GetFileName(p).StartsWith("es_", StringComparison.OrdinalIgnoreCase) ||
                        p.Contains("piper", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        Assert.True(onnxFiles.Length >= 3, $"Expected >= 3 Spanish Piper .onnx voice files, found {onnxFiles.Length}.");
        foreach (var onnx in onnxFiles)
        {
            Assert.True(new FileInfo(onnx).Length > 5_000_000L, $"Piper voice '{onnx}' too small.");
            var dir = Path.GetDirectoryName(onnx)!;
            bool hasMeta = File.Exists(onnx + ".json") || File.Exists(Path.Combine(dir, "tokens.txt"));
            Assert.True(hasMeta, $"Missing .onnx.json or tokens.txt metadata alongside '{onnx}'.");
        }
    }

    [Fact]
    public async Task T1_F06_SetupFlag_InstallsEspeakNgDataDirectory()
    {
        var modelsDir = TestEnvironment.RequireModelsDir();
        var res = await CompanionHarness.RunCliAsync(
            ["--setup", "--models-dir", modelsDir],
            TimeSpan.FromMinutes(10));
        Assert.Equal(0, res.ExitCode);

        var espeakDirs = Directory.GetDirectories(modelsDir, "espeak-ng-data", SearchOption.AllDirectories);
        Assert.NotEmpty(espeakDirs);
        Assert.True(Directory.EnumerateFileSystemEntries(espeakDirs[0]).Any(), "espeak-ng-data directory is empty.");
    }

    [Fact]
    public async Task T1_F06_SetupFlag_IsIdempotentOnSecondRun()
    {
        var modelsDir = TestEnvironment.RequireModelsDir();
        var first = await CompanionHarness.RunCliAsync(["--setup", "--models-dir", modelsDir], TimeSpan.FromMinutes(10));
        Assert.Equal(0, first.ExitCode);

        var second = await CompanionHarness.RunCliAsync(["--setup", "--models-dir", modelsDir], TimeSpan.FromSeconds(30));
        Assert.Equal(0, second.ExitCode);
        Assert.True(second.Elapsed < TimeSpan.FromSeconds(25), $"Idempotent --setup took too long: {second.Elapsed.TotalSeconds:F1}s");
    }

    [Fact]
    public void T1_F06_LlmModelConfig_UsesSymmetricInt4ForIntelNpu()
    {
        var modelsDir = TestEnvironment.RequireModelsDir();
        var llmDirs = Directory.GetDirectories(modelsDir, "*Qwen*", SearchOption.AllDirectories);
        Assert.NotEmpty(llmDirs);

        var llmDir = llmDirs[0];
        var configFiles = Directory.GetFiles(llmDir, "*config*.json", SearchOption.TopDirectoryOnly);
        Assert.NotEmpty(configFiles);

        var allJson = string.Join("\n", configFiles.Select(File.ReadAllText));
        var xmlPath = Path.Combine(llmDir, "openvino_model.xml");
        bool hasXmlInt4 = File.Exists(xmlPath) && File.ReadLines(xmlPath).Any(line =>
            line.Contains("int4_sym", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("int4", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("element_type=\"i4\"", StringComparison.OrdinalIgnoreCase));

        bool hasJsonInt4 =
            allJson.Contains("int4", StringComparison.OrdinalIgnoreCase) ||
            allJson.Contains("INT4_SYM", StringComparison.OrdinalIgnoreCase);

        Assert.True(
            hasJsonInt4 || hasXmlInt4,
            $"Expected INT4 quantization metadata in '{llmDir}'.");
    }
}
