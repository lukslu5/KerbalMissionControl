using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SharpCompress.Common;
using SharpCompress.Readers;

namespace KspMissionControl.Companion.Setup;

public sealed record SetupProgress(
    string Stage,
    string ItemName,
    long BytesDownloaded,
    long? TotalBytes,
    int CompletedItems,
    int TotalItems);

public sealed record ModelVerificationResult(
    bool IsValid,
    string? FailureReason,
    IReadOnlyList<string> MissingFiles,
    IReadOnlyList<string> CorruptFiles);

public sealed record ModelSetupResult(
    bool Success,
    string ModelsDir,
    string CacheDir,
    string LlmModelDir,
    string EspeakDataDir,
    IReadOnlyDictionary<string, string> VoiceModelDirs,
    bool DownloadedAny,
    int HttpRequestsMade,
    string Summary);

public sealed class ModelSetupService : IDisposable
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> PathLocks = new(StringComparer.OrdinalIgnoreCase);

    private readonly ModelManifest _manifest;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly Action<string> _log;
    private bool _disposed;

    public ModelSetupService(
        ModelManifest? manifest = null,
        HttpMessageHandler? httpHandler = null,
        Action<string>? log = null)
    {
        _manifest = manifest ?? ModelManifest.Default;
        _log = log ?? (_ => { });

        if (httpHandler != null)
        {
            _httpClient = new HttpClient(httpHandler, disposeHandler: false);
            _ownsHttpClient = true;
        }
        else
        {
            _httpClient = new HttpClient();
            _ownsHttpClient = true;
        }

        _httpClient.Timeout = TimeSpan.FromMinutes(30);
        _httpClient.DefaultRequestHeaders.UserAgent.Clear();
        _httpClient.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("KerbalMissionControl", "1.0"));
    }

    public ModelVerificationResult VerifyExisting(string? modelsDir = null)
    {
        string resolvedModels = ModelPaths.ResolveModelsDir(modelsDir);
        string llmDir = ModelPaths.GetLlmDir(resolvedModels, _manifest.Llm);

        var missing = new List<string>();
        var corrupt = new List<string>();

        foreach (ModelFileSpec file in _manifest.Llm.Files)
        {
            string fullPath = Path.Combine(llmDir, file.RelativePath);
            if (!File.Exists(fullPath))
            {
                if (file.IsRequired)
                {
                    missing.Add(fullPath);
                }
                continue;
            }

            if (!ValidateFile(fullPath, file.ExpectedSizeBytes, file.ExpectedSha256Hex, out _))
            {
                corrupt.Add(fullPath);
            }
        }

        foreach (TtsVoiceSpec voice in _manifest.Voices)
        {
            string voiceDir = ModelPaths.GetVoiceDir(resolvedModels, voice);
            string onnxPath = Path.Combine(voiceDir, voice.OnnxFileName);
            string tokensPath = Path.Combine(voiceDir, "tokens.txt");
            string espeakDir = Path.Combine(voiceDir, "espeak-ng-data");

            if (!File.Exists(onnxPath))
            {
                missing.Add(onnxPath);
            }
            else if (!ValidateFile(onnxPath, voice.ExpectedOnnxSizeBytes, voice.ExpectedOnnxSha256Hex, out _))
            {
                corrupt.Add(onnxPath);
            }

            if (!File.Exists(tokensPath))
            {
                missing.Add(tokensPath);
            }
            else if (new FileInfo(tokensPath).Length <= 0)
            {
                corrupt.Add(tokensPath);
            }

            if (!Directory.Exists(espeakDir))
            {
                missing.Add(espeakDir);
            }
            else
            {
                foreach (string req in ModelManifest.RequiredEspeakFiles)
                {
                    string reqPath = Path.Combine(espeakDir, req);
                    if (!File.Exists(reqPath))
                    {
                        missing.Add(reqPath);
                    }
                    else if (new FileInfo(reqPath).Length <= 0)
                    {
                        corrupt.Add(reqPath);
                    }
                }
            }
        }

        bool valid = missing.Count == 0 && corrupt.Count == 0;
        string? reason = valid
            ? null
            : $"Missing {missing.Count} item(s), corrupt {corrupt.Count} item(s) under '{resolvedModels}'.";

        return new ModelVerificationResult(valid, reason, missing, corrupt);
    }

    public async Task<ModelSetupResult> EnsureModelsReadyAsync(
        string? modelsDir = null,
        string? cacheDir = null,
        IProgress<SetupProgress>? progress = null,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        string resolvedModels = ModelPaths.ResolveModelsDir(modelsDir);
        string resolvedCache = ModelPaths.ResolveCacheDir(cacheDir);
        string llmDir = ModelPaths.GetLlmDir(resolvedModels, _manifest.Llm);
        string ttsRoot = ModelPaths.GetTtsRootDir(resolvedModels);

        SemaphoreSlim pathLock = PathLocks.GetOrAdd(resolvedModels, _ => new SemaphoreSlim(1, 1));
        await pathLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(resolvedModels);
            Directory.CreateDirectory(resolvedCache);
            Directory.CreateDirectory(llmDir);
            Directory.CreateDirectory(ttsRoot);

            CleanupStaleArtifacts(llmDir);
            CleanupStaleArtifacts(ttsRoot);

            int totalItems = _manifest.Llm.Files.Count + _manifest.Voices.Count;
            int completedItems = 0;
            bool downloadedAny = false;
            int httpRequestsMade = 0;

            foreach (ModelFileSpec file in _manifest.Llm.Files)
            {
                ct.ThrowIfCancellationRequested();
                string destPath = Path.Combine(llmDir, file.RelativePath);
                string? destParent = Path.GetDirectoryName(destPath);
                if (!string.IsNullOrEmpty(destParent))
                {
                    Directory.CreateDirectory(destParent);
                }

                if (File.Exists(destPath))
                {
                    if (ValidateFile(destPath, file.ExpectedSizeBytes, file.ExpectedSha256Hex, out string? mismatchReason))
                    {
                        completedItems++;
                        progress?.Report(new SetupProgress("LLM", file.RelativePath, file.ExpectedSizeBytes, file.ExpectedSizeBytes, completedItems, totalItems));
                        continue;
                    }

                    _log($"[Setup] Removing corrupt LLM file '{destPath}': {mismatchReason}");
                    File.Delete(destPath);
                }

                _log($"[Setup] Downloading LLM file '{file.RelativePath}' from '{file.DownloadUrl}'...");
                httpRequestsMade++;
                await DownloadFileAtomicAsync(
                    file.DownloadUrl,
                    destPath,
                    file.ExpectedSizeBytes,
                    file.ExpectedSha256Hex,
                    bytes => progress?.Report(new SetupProgress("LLM", file.RelativePath, bytes, file.ExpectedSizeBytes > 0 ? file.ExpectedSizeBytes : null, completedItems, totalItems)),
                    ct).ConfigureAwait(false);

                downloadedAny = true;
                completedItems++;
                progress?.Report(new SetupProgress("LLM", file.RelativePath, file.ExpectedSizeBytes, file.ExpectedSizeBytes, completedItems, totalItems));
            }

            var voiceDirs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            string primaryEspeakDir = string.Empty;

            foreach (TtsVoiceSpec voice in _manifest.Voices)
            {
                ct.ThrowIfCancellationRequested();
                string voiceDir = ModelPaths.GetVoiceDir(resolvedModels, voice);
                CleanupStaleArtifacts(voiceDir);

                if (IsVoiceValid(voiceDir, voice, out string? voiceReason))
                {
                    voiceDirs[voice.Id] = voiceDir;
                    if (string.IsNullOrEmpty(primaryEspeakDir))
                    {
                        primaryEspeakDir = Path.Combine(voiceDir, "espeak-ng-data");
                    }

                    completedItems++;
                    progress?.Report(new SetupProgress("TTS", voice.Id, voice.ArchiveSizeBytes, voice.ArchiveSizeBytes, completedItems, totalItems));
                    continue;
                }

                _log($"[Setup] Installing Piper voice '{voice.Id}' ({voiceReason})...");
                string archiveTmpPath = Path.Combine(ttsRoot, $"{voice.Id}.tar.bz2.part.{Guid.NewGuid():N}");
                string stagingDir = Path.Combine(ttsRoot, $"{voice.Id}.extracting.{Guid.NewGuid():N}");

                try
                {
                    httpRequestsMade++;
                    await DownloadArchiveAsync(
                        voice.ArchiveUrl,
                        archiveTmpPath,
                        voice.ArchiveSizeBytes,
                        voice.ArchiveSha256Hex,
                        bytes => progress?.Report(new SetupProgress("TTS", voice.Id, bytes, voice.ArchiveSizeBytes > 0 ? voice.ArchiveSizeBytes : null, completedItems, totalItems)),
                        ct).ConfigureAwait(false);

                    ExtractTarBz2Safely(archiveTmpPath, stagingDir, voice.Id);

                    if (!IsVoiceValid(stagingDir, voice, out string? extractedReason))
                    {
                        throw new InvalidDataException($"Extracted archive for '{voice.Id}' failed validation: {extractedReason}");
                    }

                    WriteVerifiedMarker(stagingDir, voice);

                    if (Directory.Exists(voiceDir))
                    {
                        Directory.Delete(voiceDir, recursive: true);
                    }

                    Directory.Move(stagingDir, voiceDir);
                    downloadedAny = true;
                }
                finally
                {
                    TryDeleteFile(archiveTmpPath);
                    TryDeleteDirectory(stagingDir);
                }

                voiceDirs[voice.Id] = voiceDir;
                if (string.IsNullOrEmpty(primaryEspeakDir))
                {
                    primaryEspeakDir = Path.Combine(voiceDir, "espeak-ng-data");
                }

                completedItems++;
                progress?.Report(new SetupProgress("TTS", voice.Id, voice.ArchiveSizeBytes, voice.ArchiveSizeBytes, completedItems, totalItems));
            }

            ModelVerificationResult finalVerify = VerifyExisting(resolvedModels);
            if (!finalVerify.IsValid)
            {
                throw new InvalidDataException($"Post-setup verification failed: {finalVerify.FailureReason}");
            }

            string summary = downloadedAny
                ? $"Models verified and downloaded ({httpRequestsMade} HTTP request(s)) into '{resolvedModels}'."
                : $"All models already verified in '{resolvedModels}' (0 HTTP requests).";

            _log($"[Setup] {summary}");
            return new ModelSetupResult(
                Success: true,
                ModelsDir: resolvedModels,
                CacheDir: resolvedCache,
                LlmModelDir: llmDir,
                EspeakDataDir: primaryEspeakDir,
                VoiceModelDirs: voiceDirs,
                DownloadedAny: downloadedAny,
                HttpRequestsMade: httpRequestsMade,
                Summary: summary);
        }
        finally
        {
            pathLock.Release();
        }
    }

    public static void ExtractTarBz2Safely(string archivePath, string stagingDir, string? stripPrefix = null)
    {
        if (!File.Exists(archivePath))
        {
            throw new FileNotFoundException("Archive file not found.", archivePath);
        }

        if (Directory.Exists(stagingDir))
        {
            Directory.Delete(stagingDir, recursive: true);
        }

        Directory.CreateDirectory(stagingDir);
        string stagingRootFull = Path.GetFullPath(stagingDir);
        if (!stagingRootFull.EndsWith(Path.DirectorySeparatorChar))
        {
            stagingRootFull += Path.DirectorySeparatorChar;
        }

        using FileStream fs = File.OpenRead(archivePath);
        using IReader reader = ReaderFactory.OpenReader(fs, new ReaderOptions());
        while (reader.MoveToNextEntry())
        {
            IEntry entry = reader.Entry;
            string? rawKey = entry.Key;
            if (string.IsNullOrWhiteSpace(rawKey))
            {
                continue;
            }

            string normalized = rawKey.Replace('\\', '/').Trim();
            while (normalized.StartsWith("./", StringComparison.Ordinal))
            {
                normalized = normalized[2..];
            }

            if (normalized.StartsWith("/", StringComparison.Ordinal) ||
                (normalized.Length >= 2 && normalized[1] == ':'))
            {
                throw new InvalidDataException($"Blocked rooted archive entry path (Zip-Slip): '{rawKey}'.");
            }

            string[] segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
            foreach (string seg in segments)
            {
                if (seg == "..")
                {
                    throw new InvalidDataException($"Blocked path traversal archive entry (Zip-Slip): '{rawKey}'.");
                }
            }

            if (segments.Length == 0)
            {
                continue;
            }

            int startIndex = 0;
            if (!string.IsNullOrWhiteSpace(stripPrefix) &&
                string.Equals(segments[0], stripPrefix, StringComparison.OrdinalIgnoreCase))
            {
                startIndex = 1;
            }

            if (startIndex >= segments.Length)
            {
                continue;
            }

            string relativeTarget = Path.Combine(segments[startIndex..]);
            string destPath = Path.GetFullPath(Path.Combine(stagingDir, relativeTarget));
            if (!destPath.StartsWith(stagingRootFull, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"Archive entry '{rawKey}' escapes staging directory '{stagingDir}'.");
            }

            if (entry.IsDirectory)
            {
                Directory.CreateDirectory(destPath);
                continue;
            }

            string? parent = Path.GetDirectoryName(destPath);
            if (!string.IsNullOrEmpty(parent))
            {
                Directory.CreateDirectory(parent);
            }

            using Stream entryStream = reader.OpenEntryStream();
            using FileStream outFs = new(destPath, FileMode.Create, FileAccess.Write, FileShare.None);
            entryStream.CopyTo(outFs);
        }
    }

    private static bool IsVoiceValid(string voiceDir, TtsVoiceSpec voice, out string? reason)
    {
        if (!Directory.Exists(voiceDir))
        {
            reason = "voice directory missing";
            return false;
        }

        string onnxPath = Path.Combine(voiceDir, voice.OnnxFileName);
        if (!File.Exists(onnxPath))
        {
            reason = $"missing {voice.OnnxFileName}";
            return false;
        }

        if (!ValidateFile(onnxPath, voice.ExpectedOnnxSizeBytes, voice.ExpectedOnnxSha256Hex, out string? onnxReason))
        {
            reason = $"invalid {voice.OnnxFileName}: {onnxReason}";
            return false;
        }

        string tokensPath = Path.Combine(voiceDir, "tokens.txt");
        if (!File.Exists(tokensPath) || new FileInfo(tokensPath).Length <= 0)
        {
            reason = "missing or empty tokens.txt";
            return false;
        }

        string espeakDir = Path.Combine(voiceDir, "espeak-ng-data");
        if (!Directory.Exists(espeakDir))
        {
            reason = "missing espeak-ng-data";
            return false;
        }

        foreach (string req in ModelManifest.RequiredEspeakFiles)
        {
            string reqPath = Path.Combine(espeakDir, req);
            if (!File.Exists(reqPath) || new FileInfo(reqPath).Length <= 0)
            {
                reason = $"missing or empty espeak-ng-data/{req}";
                return false;
            }
        }

        reason = null;
        return true;
    }

    private static bool ValidateFile(string path, long expectedSize, string? expectedSha256Hex, out string? reason)
    {
        var fi = new FileInfo(path);
        if (!fi.Exists || fi.Length <= 0)
        {
            reason = "file is empty or missing";
            return false;
        }

        if (expectedSize > 0 && fi.Length != expectedSize)
        {
            reason = $"size mismatch (expected {expectedSize} B, actual {fi.Length} B)";
            return false;
        }

        if (!string.IsNullOrWhiteSpace(expectedSha256Hex))
        {
            string actualSha = ComputeSha256Hex(path);
            if (!string.Equals(actualSha, expectedSha256Hex.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                reason = $"SHA256 mismatch (expected {expectedSha256Hex}, actual {actualSha})";
                return false;
            }
        }

        reason = null;
        return true;
    }

    private static string ComputeSha256Hex(string path)
    {
        using FileStream fs = File.OpenRead(path);
        byte[] hash = SHA256.HashData(fs);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private async Task DownloadFileAtomicAsync(
        string url,
        string destPath,
        long expectedSize,
        string? expectedSha256Hex,
        Action<long> onBytes,
        CancellationToken ct)
    {
        string tmpPath = $"{destPath}.part.{Guid.NewGuid():N}";
        try
        {
            (long downloadedBytes, string actualSha256, string? serverEtagSha256) =
                await StreamDownloadAsync(url, tmpPath, onBytes, ct).ConfigureAwait(false);

            if (downloadedBytes <= 0)
            {
                throw new InvalidDataException($"Downloaded 0 bytes from '{url}'.");
            }

            if (expectedSize > 0 && downloadedBytes != expectedSize)
            {
                throw new InvalidDataException(
                    $"Downloaded size mismatch for '{Path.GetFileName(destPath)}': expected {expectedSize} B, got {downloadedBytes} B.");
            }

            string? shaToCheck = !string.IsNullOrWhiteSpace(expectedSha256Hex)
                ? expectedSha256Hex.Trim()
                : serverEtagSha256;

            if (!string.IsNullOrWhiteSpace(shaToCheck) &&
                !string.Equals(actualSha256, shaToCheck, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException(
                    $"Downloaded SHA256 mismatch for '{Path.GetFileName(destPath)}': expected {shaToCheck}, got {actualSha256}.");
            }

            File.Move(tmpPath, destPath, overwrite: true);
        }
        finally
        {
            TryDeleteFile(tmpPath);
        }
    }

    private async Task DownloadArchiveAsync(
        string url,
        string archiveTmpPath,
        long expectedSize,
        string expectedSha256Hex,
        Action<long> onBytes,
        CancellationToken ct)
    {
        (long downloadedBytes, string actualSha256, _) =
            await StreamDownloadAsync(url, archiveTmpPath, onBytes, ct).ConfigureAwait(false);

        if (downloadedBytes <= 0)
        {
            throw new InvalidDataException($"Downloaded 0 bytes from '{url}'.");
        }

        if (expectedSize > 0 && downloadedBytes != expectedSize)
        {
            throw new InvalidDataException(
                $"Archive size mismatch for '{url}': expected {expectedSize} B, got {downloadedBytes} B.");
        }

        if (!string.IsNullOrWhiteSpace(expectedSha256Hex) &&
            !string.Equals(actualSha256, expectedSha256Hex.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(
                $"Archive SHA256 mismatch for '{url}': expected {expectedSha256Hex}, got {actualSha256}.");
        }
    }

    private async Task<(long Bytes, string Sha256Hex, string? ServerSha256Hex)> StreamDownloadAsync(
        string url,
        string tmpPath,
        Action<long> onBytes,
        CancellationToken ct)
    {
        string? tmpParent = Path.GetDirectoryName(tmpPath);
        if (!string.IsNullOrEmpty(tmpParent))
        {
            Directory.CreateDirectory(tmpParent);
        }

        const int maxAttempts = 3;
        Exception? lastException = null;

        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using HttpResponseMessage response = await _httpClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();

                string? serverSha = ExtractSha256Header(response);

                using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                await using Stream netStream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using var fileStream = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);

                byte[] buffer = new byte[81920];
                long totalRead = 0;
                while (true)
                {
                    int read = await netStream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false);
                    if (read <= 0)
                    {
                        break;
                    }

                    hasher.AppendData(buffer, 0, read);
                    await fileStream.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    totalRead += read;
                    onBytes(totalRead);
                }

                await fileStream.FlushAsync(ct).ConfigureAwait(false);
                string shaHex = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
                return (totalRead, shaHex, serverSha);
            }
            catch (Exception ex) when (attempt < maxAttempts && !ct.IsCancellationRequested && (ex is HttpRequestException || ex is IOException))
            {
                lastException = ex;
                TryDeleteFile(tmpPath);
                _log($"[Setup] Transient download error on attempt {attempt}/{maxAttempts} for '{url}': {ex.Message}. Retrying...");
                await Task.Delay(TimeSpan.FromMilliseconds(500 * attempt), ct).ConfigureAwait(false);
            }
        }

        throw lastException ?? new HttpRequestException($"Failed to download '{url}' after {maxAttempts} attempts.");
    }

    private static string? ExtractSha256Header(HttpResponseMessage response)
    {
        if (response.Headers.TryGetValues("X-Linked-ETag", out IEnumerable<string>? vals))
        {
            foreach (string raw in vals)
            {
                string trimmed = raw.Trim().Trim('"');
                if (trimmed.Length == 64 && IsHex(trimmed))
                {
                    return trimmed.ToLowerInvariant();
                }
            }
        }

        return null;
    }

    private static bool IsHex(string s)
    {
        foreach (char c in s)
        {
            bool ok = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
            if (!ok)
            {
                return false;
            }
        }

        return true;
    }

    private static void WriteVerifiedMarker(string voiceDir, TtsVoiceSpec voice)
    {
        string markerPath = Path.Combine(voiceDir, ".verified.json");
        var payload = new
        {
            voice.Id,
            voice.OnnxFileName,
            voice.ExpectedOnnxSha256Hex,
            VerifiedUtc = DateTime.UtcNow
        };
        File.WriteAllText(markerPath, JsonSerializer.Serialize(payload));
    }

    private static void CleanupStaleArtifacts(string dir)
    {
        if (!Directory.Exists(dir))
        {
            return;
        }

        foreach (string file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
        {
            string name = Path.GetFileName(file);
            if (name.Contains(".part.", StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith(".part", StringComparison.OrdinalIgnoreCase) ||
                name.Contains(".tmp.", StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
            {
                TryDeleteFile(file);
            }
        }

        foreach (string subDir in Directory.EnumerateDirectories(dir, "*.extracting.*", SearchOption.TopDirectoryOnly))
        {
            TryDeleteDirectory(subDir);
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Best-effort cleanup.
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
            // Best-effort cleanup.
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }
}
