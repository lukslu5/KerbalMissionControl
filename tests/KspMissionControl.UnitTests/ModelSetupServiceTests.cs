using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using KspMissionControl.Companion.Setup;
using SharpCompress.Common;
using SharpCompress.Writers;
using SharpCompress.Writers.Tar;
using Xunit;

namespace KspMissionControl.UnitTests;

public sealed class ModelSetupServiceTests : IDisposable
{
    private readonly string _tempRoot;

    public ModelSetupServiceTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "kmc_setup_tests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }

    [Fact]
    public void ModelPaths_ResolvesDefaultsAndExplicitOverrides()
    {
        string defaultModels = ModelPaths.ResolveModelsDir(null);
        string defaultCache = ModelPaths.ResolveCacheDir("   ");
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        Assert.False(defaultModels.StartsWith(Path.GetFullPath(localAppData), StringComparison.OrdinalIgnoreCase));
        Assert.False(defaultCache.StartsWith(Path.GetFullPath(localAppData), StringComparison.OrdinalIgnoreCase));
        Assert.EndsWith(Path.Combine("PluginData", "Companion", "models"), defaultModels, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith(Path.Combine("PluginData", "Companion", "ov_cache"), defaultCache, StringComparison.OrdinalIgnoreCase);

        string customModels = Path.Combine(_tempRoot, "custom models", "sub");
        string customCache = Path.Combine(_tempRoot, "custom cache");
        Assert.Equal(Path.GetFullPath(customModels), ModelPaths.ResolveModelsDir(customModels));
        Assert.Equal(Path.GetFullPath(customCache), ModelPaths.ResolveCacheDir(customCache));
    }

    [Fact]
    public void ModelPaths_ToNativePath_PreservesShortSpacedPathsAndCompactsLongPaths()
    {
        Assert.Equal(string.Empty, ModelPaths.ToNativePath(string.Empty));

        string shortSpacedDir = Path.Combine(_tempRoot, "My Models Folder");
        Directory.CreateDirectory(shortSpacedDir);
        if (shortSpacedDir.Length < 200)
        {
            Assert.Equal(shortSpacedDir, ModelPaths.ToNativePath(shortSpacedDir, maxSafeLength: 200));
        }

        string deepDir = Path.Combine(
            _tempRoot,
            new string('a', 90) + " spaced",
            new string('b', 90) + " nested",
            "My Models Folder");
        Directory.CreateDirectory(deepDir);
        string deepFile = Path.Combine(deepDir, "es_ES-sharvard-medium.onnx");
        File.WriteAllBytes(deepFile, [1, 2, 3, 4]);
        Assert.True(deepFile.Length >= 260, $"Expected test path >= 260 chars, got {deepFile.Length}");

        string nativeDir = ModelPaths.ToNativePath(deepDir, maxSafeLength: 200);
        string nativeFile = ModelPaths.ToNativePath(deepFile, maxSafeLength: 240);

        Assert.True(Directory.Exists(nativeDir));
        Assert.True(File.Exists(nativeFile));
        if (OperatingSystem.IsWindows())
        {
            Assert.True(nativeFile.Length < 260, $"Expected 8.3 short path < 260 chars on Windows, got {nativeFile.Length}: {nativeFile}");
        }
    }

    [Fact]
    public void DefaultManifest_ContainsQwenInt4AndFourSpanishVoices()
    {
        ModelManifest manifest = ModelManifest.Default;
        Assert.Equal("OpenVINO/Qwen2.5-1.5B-Instruct-int4-ov", manifest.Llm.RepoId);
        Assert.Equal(14, manifest.Llm.Files.Count);
        Assert.All(manifest.Llm.Files, f =>
        {
            Assert.False(string.IsNullOrWhiteSpace(f.ExpectedSha256Hex), $"Missing SHA256 for {f.RelativePath}");
            Assert.Equal(64, f.ExpectedSha256Hex!.Length);
        });
        Assert.Contains(manifest.Llm.Files, f => f.RelativePath == "openvino_model.bin" && !string.IsNullOrEmpty(f.ExpectedSha256Hex));
        Assert.Contains(manifest.Llm.Files, f => f.RelativePath == "openvino_model.xml" && !string.IsNullOrEmpty(f.ExpectedSha256Hex));

        Assert.Equal(4, manifest.Voices.Count);
        Assert.Contains(manifest.Voices, v => v.Id == "vits-piper-es_ES-davefx-medium");
        Assert.Contains(manifest.Voices, v => v.Id == "vits-piper-es_ES-sharvard-medium" && v.SpeakerCount == 2);
        Assert.Contains(manifest.Voices, v => v.Id == "vits-piper-es_MX-ald-medium");
        Assert.Contains(manifest.Voices, v => v.Id == "vits-piper-es_MX-claude-high");
    }

    [Fact]
    public async Task EnsureModelsReadyAsync_DownloadsVerifiesAndIsIdempotent()
    {
        byte[] xmlBytes = Encoding.UTF8.GetBytes("<net name=\"qwen\"/>");
        byte[] binBytes = Encoding.UTF8.GetBytes("OPEN_VINO_WEIGHTS_BYTES_0123456789");
        byte[] onnxBytes = Encoding.UTF8.GetBytes("PIPER_ONNX_FAKE_MODEL_PAYLOAD");
        byte[] archiveBytes = CreateVoiceTarBz2(
            "vits-piper-es_ES-test",
            "es_ES-test.onnx",
            onnxBytes);

        var (manifest, urls) = CreateSyntheticManifest(xmlBytes, binBytes, onnxBytes, archiveBytes);
        var handler = new FakeHttpHandler(urls);
        using var service = new ModelSetupService(manifest, handler);

        string modelsDir = Path.Combine(_tempRoot, "models");
        string cacheDir = Path.Combine(_tempRoot, "ov_cache");

        // Pre-seed stale .part file to verify cleanup
        string stalePart = Path.Combine(modelsDir, "llm", "test-llm", "openvino_model.bin.part.stale");
        Directory.CreateDirectory(Path.GetDirectoryName(stalePart)!);
        await File.WriteAllTextAsync(stalePart, "junk");

        ModelSetupResult first = await service.EnsureModelsReadyAsync(modelsDir, cacheDir);
        Assert.True(first.Success);
        Assert.True(first.DownloadedAny);
        Assert.Equal(3, first.HttpRequestsMade);
        Assert.False(File.Exists(stalePart));
        Assert.True(service.VerifyExisting(modelsDir).IsValid);

        // Second run must be completely idempotent (0 HTTP requests)
        int callsBefore = handler.RequestCount;
        ModelSetupResult second = await service.EnsureModelsReadyAsync(modelsDir, cacheDir);
        Assert.True(second.Success);
        Assert.False(second.DownloadedAny);
        Assert.Equal(0, second.HttpRequestsMade);
        Assert.Equal(callsBefore, handler.RequestCount);
    }

    [Fact]
    public async Task EnsureModelsReadyAsync_DetectsAndRepairsCorruptFile()
    {
        byte[] xmlBytes = Encoding.UTF8.GetBytes("<net name=\"qwen\"/>");
        byte[] binBytes = Encoding.UTF8.GetBytes("VALID_BINARY_PAYLOAD_12345");
        byte[] onnxBytes = Encoding.UTF8.GetBytes("PIPER_ONNX_PAYLOAD");
        byte[] archiveBytes = CreateVoiceTarBz2("vits-piper-es_ES-test", "es_ES-test.onnx", onnxBytes);

        var (manifest, urls) = CreateSyntheticManifest(xmlBytes, binBytes, onnxBytes, archiveBytes);
        var handler = new FakeHttpHandler(urls);
        using var service = new ModelSetupService(manifest, handler);

        string modelsDir = Path.Combine(_tempRoot, "models_repair");
        string cacheDir = Path.Combine(_tempRoot, "cache_repair");

        _ = await service.EnsureModelsReadyAsync(modelsDir, cacheDir);
        Assert.True(service.VerifyExisting(modelsDir).IsValid);

        // Corrupt the LLM .bin and delete a required espeak file
        string binPath = Path.Combine(modelsDir, "llm", "test-llm", "openvino_model.bin");
        await File.WriteAllBytesAsync(binPath, [1, 2, 3]);
        string phontabPath = Path.Combine(modelsDir, "tts", "vits-piper-es_ES-test", "espeak-ng-data", "phontab");
        File.Delete(phontabPath);

        ModelVerificationResult broken = service.VerifyExisting(modelsDir);
        Assert.False(broken.IsValid);
        Assert.Contains(binPath, broken.CorruptFiles);
        Assert.Contains(phontabPath, broken.MissingFiles);

        ModelSetupResult repaired = await service.EnsureModelsReadyAsync(modelsDir, cacheDir);
        Assert.True(repaired.Success);
        Assert.True(repaired.DownloadedAny);
        Assert.Equal(2, repaired.HttpRequestsMade);
        Assert.True(service.VerifyExisting(modelsDir).IsValid);
        Assert.Equal(binBytes, await File.ReadAllBytesAsync(binPath));
    }

    [Fact]
    public async Task EnsureModelsReadyAsync_FailedDownloadCleansUpPartFile()
    {
        byte[] xmlBytes = Encoding.UTF8.GetBytes("<net/>");
        byte[] binBytes = Encoding.UTF8.GetBytes("EXPECTED_BIN");
        byte[] onnxBytes = Encoding.UTF8.GetBytes("ONNX");
        byte[] archiveBytes = CreateVoiceTarBz2("vits-piper-es_ES-test", "es_ES-test.onnx", onnxBytes);

        var (manifest, urls) = CreateSyntheticManifest(xmlBytes, binBytes, onnxBytes, archiveBytes);
        // Corrupt server response for openvino_model.bin (wrong SHA256/size)
        urls["https://example.test/llm/openvino_model.bin"] = Encoding.UTF8.GetBytes("WRONG_BYTES");

        var handler = new FakeHttpHandler(urls);
        using var service = new ModelSetupService(manifest, handler);

        string modelsDir = Path.Combine(_tempRoot, "models_fail");
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            service.EnsureModelsReadyAsync(modelsDir, Path.Combine(_tempRoot, "cache_fail")));

        string llmDir = Path.Combine(modelsDir, "llm", "test-llm");
        Assert.False(File.Exists(Path.Combine(llmDir, "openvino_model.bin")));
        Assert.Empty(Directory.GetFiles(llmDir, "*.part*", SearchOption.AllDirectories));
    }

    [Fact]
    public void ExtractTarBz2Safely_BlocksZipSlipTraversal()
    {
        string archivePath = Path.Combine(_tempRoot, "zipslip.tar.bz2");
        using (FileStream fs = File.Create(archivePath))
        using (var tar = WriterFactory.OpenWriter(fs, ArchiveType.Tar, new TarWriterOptions(CompressionType.BZip2, true)))
        {
            using var ms = new MemoryStream(Encoding.UTF8.GetBytes("evil"));
            tar.Write("../../evil.txt", ms, DateTime.UtcNow);
        }

        string stagingDir = Path.Combine(_tempRoot, "staging");
        Assert.Throws<InvalidDataException>(() => ModelSetupService.ExtractTarBz2Safely(archivePath, stagingDir));
        Assert.False(File.Exists(Path.Combine(_tempRoot, "evil.txt")));
    }

    [Fact]
    public async Task VerifyExisting_DetectsExactSizeCorruptXmlFile_AndRepairsIt()
    {
        byte[] xmlBytes = Encoding.UTF8.GetBytes("<net name=\"qwen\" version=\"11\"/>");
        byte[] binBytes = Encoding.UTF8.GetBytes("VALID_BINARY_PAYLOAD_12345");
        byte[] onnxBytes = Encoding.UTF8.GetBytes("PIPER_ONNX_PAYLOAD");
        byte[] archiveBytes = CreateVoiceTarBz2("vits-piper-es_ES-test", "es_ES-test.onnx", onnxBytes);

        var (manifest, urls) = CreateSyntheticManifest(xmlBytes, binBytes, onnxBytes, archiveBytes);
        var handler = new FakeHttpHandler(urls);
        using var service = new ModelSetupService(manifest, handler);

        string modelsDir = Path.Combine(_tempRoot, "models_xml_sha");
        string cacheDir = Path.Combine(_tempRoot, "cache_xml_sha");

        _ = await service.EnsureModelsReadyAsync(modelsDir, cacheDir);
        Assert.True(service.VerifyExisting(modelsDir).IsValid);

        // Overwrite openvino_model.xml with exact same byte count of 'X' characters
        string xmlPath = Path.Combine(modelsDir, "llm", "test-llm", "openvino_model.xml");
        byte[] corruptSameSize = Enumerable.Repeat((byte)'X', xmlBytes.Length).ToArray();
        await File.WriteAllBytesAsync(xmlPath, corruptSameSize);

        ModelVerificationResult broken = service.VerifyExisting(modelsDir);
        Assert.False(broken.IsValid);
        Assert.Contains(xmlPath, broken.CorruptFiles);

        ModelSetupResult repaired = await service.EnsureModelsReadyAsync(modelsDir, cacheDir);
        Assert.True(repaired.Success);
        Assert.Equal(1, repaired.HttpRequestsMade);
        Assert.True(service.VerifyExisting(modelsDir).IsValid);
        Assert.Equal(xmlBytes, await File.ReadAllBytesAsync(xmlPath));
    }

    private static (ModelManifest Manifest, Dictionary<string, byte[]> Urls) CreateSyntheticManifest(
        byte[] xmlBytes,
        byte[] binBytes,
        byte[] onnxBytes,
        byte[] archiveBytes)
    {
        string xmlSha = Sha256Hex(xmlBytes);
        string binSha = Sha256Hex(binBytes);
        string onnxSha = Sha256Hex(onnxBytes);
        string archiveSha = Sha256Hex(archiveBytes);

        var llm = new LlmModelSpec(
            "test-llm",
            "test/llm",
            Path.Combine("llm", "test-llm"),
            [
                new ModelFileSpec("openvino_model.xml", "https://example.test/llm/openvino_model.xml", xmlBytes.Length, xmlSha),
                new ModelFileSpec("openvino_model.bin", "https://example.test/llm/openvino_model.bin", binBytes.Length, binSha)
            ]);

        var voice = new TtsVoiceSpec(
            Id: "vits-piper-es_ES-test",
            DisplayName: "Test Voice",
            RelativeFolder: Path.Combine("tts", "vits-piper-es_ES-test"),
            OnnxFileName: "es_ES-test.onnx",
            ExpectedOnnxSizeBytes: onnxBytes.Length,
            ExpectedOnnxSha256Hex: onnxSha,
            ArchiveUrl: "https://example.test/tts/vits-piper-es_ES-test.tar.bz2",
            ArchiveSizeBytes: archiveBytes.Length,
            ArchiveSha256Hex: archiveSha);

        var urls = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["https://example.test/llm/openvino_model.xml"] = xmlBytes,
            ["https://example.test/llm/openvino_model.bin"] = binBytes,
            ["https://example.test/tts/vits-piper-es_ES-test.tar.bz2"] = archiveBytes
        };

        return (new ModelManifest(llm, [voice]), urls);
    }

    private static byte[] CreateVoiceTarBz2(string folderPrefix, string onnxFileName, byte[] onnxBytes)
    {
        using var outMs = new MemoryStream();
        using (var tar = WriterFactory.OpenWriter(outMs, ArchiveType.Tar, new TarWriterOptions(CompressionType.BZip2, true)))
        {
            WriteEntry(tar, $"{folderPrefix}/{onnxFileName}", onnxBytes);
            WriteEntry(tar, $"{folderPrefix}/tokens.txt", Encoding.UTF8.GetBytes("a 1\nb 2\n"));
            foreach (string req in ModelManifest.RequiredEspeakFiles)
            {
                WriteEntry(tar, $"{folderPrefix}/espeak-ng-data/{req}", Encoding.UTF8.GetBytes($"espeak-{req}"));
            }
        }
        return outMs.ToArray();
    }

    private static void WriteEntry(IWriter writer, string name, byte[] data)
    {
        using var ms = new MemoryStream(data);
        writer.Write(name, ms, DateTime.UtcNow);
    }

    private static string Sha256Hex(byte[] bytes)
    {
        return Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    }

    private sealed class FakeHttpHandler : HttpMessageHandler
    {
        private readonly Dictionary<string, byte[]> _routes;
        public int RequestCount { get; private set; }

        public FakeHttpHandler(Dictionary<string, byte[]> routes)
        {
            _routes = routes;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            string url = request.RequestUri?.ToString() ?? string.Empty;
            if (!_routes.TryGetValue(url, out byte[]? payload))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }

            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(payload)
            };
            resp.Headers.TryAddWithoutValidation("X-Linked-ETag", Sha256Hex(payload));
            return Task.FromResult(resp);
        }
    }
}
