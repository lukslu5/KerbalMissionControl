using System.Security.Cryptography;
using System.Text.Json;
using Xunit.Sdk;

namespace KspMissionControl.E2ETests.Infrastructure;

public sealed record BaselineEntry
{
    public string Group { get; init; } = string.Empty;
    public string RelativePath { get; init; } = string.Empty;
    public long Length { get; init; }
    public string LastWriteTimeUtc { get; init; } = string.Empty;
    public string Sha256 { get; init; } = string.Empty;
}

public sealed record BaselineDiffReport(
    int TotalBaselineEntries,
    int TotalObservedFiles,
    IReadOnlyList<string> MissingFiles,
    IReadOnlyList<string> ExtraFiles,
    IReadOnlyList<string> ChangedLengthFiles,
    IReadOnlyList<string> ChangedTimestampFiles,
    IReadOnlyList<string> ChangedHashFiles)
{
    public bool IsClean =>
        MissingFiles.Count == 0 &&
        ExtraFiles.Count == 0 &&
        ChangedLengthFiles.Count == 0 &&
        ChangedTimestampFiles.Count == 0 &&
        ChangedHashFiles.Count == 0;

    public string FormatSummary() =>
        $"Baseline={TotalBaselineEntries}, Observed={TotalObservedFiles}, " +
        $"Missing={MissingFiles.Count}, Extra={ExtraFiles.Count}, " +
        $"ChangedLength={ChangedLengthFiles.Count}, ChangedTimestamp={ChangedTimestampFiles.Count}, ChangedHash={ChangedHashFiles.Count}";
}

public static class ProtectedBaselineVerifier
{
    public static readonly string[] ProtectedGroups =
    [
        "saves",
        ".retooled",
        @"PluginData\TextureCache"
    ];

    public static IReadOnlyList<BaselineEntry> LoadBaseline(string baselineJsonPath)
    {
        if (!File.Exists(baselineJsonPath))
            throw new XunitException($"Protected baseline JSON not found: '{baselineJsonPath}'.");

        var json = File.ReadAllText(baselineJsonPath);
        var entries = JsonSerializer.Deserialize<List<BaselineEntry>>(json, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        });

        if (entries is null || entries.Count == 0)
            throw new XunitException($"Protected baseline JSON '{baselineJsonPath}' was empty or invalid.");

        return entries;
    }

    public static BaselineDiffReport Verify(string kspRootDir, string baselineJsonPath, IEnumerable<string>? groupsOverride = null)
    {
        var entries = LoadBaseline(baselineJsonPath);
        var expectedByRelPath = new Dictionary<string, BaselineEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in entries)
        {
            var normRel = NormalizeRelPath(e.RelativePath);
            expectedByRelPath[normRel] = e;
        }

        var groups = (groupsOverride ?? ProtectedGroups).ToArray();
        var observedRelPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var missing = new List<string>();
        var extra = new List<string>();
        var changedLen = new List<string>();
        var changedTime = new List<string>();
        var changedHash = new List<string>();

        foreach (var group in groups)
        {
            var groupDir = Path.Combine(kspRootDir, group);
            if (!Directory.Exists(groupDir))
                continue;

            foreach (var fullPath in Directory.EnumerateFiles(groupDir, "*", SearchOption.AllDirectories))
            {
                var rel = NormalizeRelPath(Path.GetRelativePath(kspRootDir, fullPath));
                observedRelPaths.Add(rel);

                if (!expectedByRelPath.TryGetValue(rel, out var expected))
                {
                    extra.Add(rel);
                    continue;
                }

                var info = new FileInfo(fullPath);
                if (info.Length != expected.Length)
                    changedLen.Add($"{rel} (expected {expected.Length}, actual {info.Length})");

                var actualTs = info.LastWriteTimeUtc.ToString("O");
                if (!TimestampsMatch(expected.LastWriteTimeUtc, info.LastWriteTimeUtc))
                    changedTime.Add($"{rel} (expected {expected.LastWriteTimeUtc}, actual {actualTs})");

                var actualHash = ComputeSha256Hex(fullPath);
                if (!string.Equals(actualHash, expected.Sha256, StringComparison.OrdinalIgnoreCase))
                    changedHash.Add($"{rel} (expected {expected.Sha256}, actual {actualHash})");
            }
        }

        foreach (var expectedRel in expectedByRelPath.Keys)
        {
            if (!observedRelPaths.Contains(expectedRel))
                missing.Add(expectedRel);
        }

        return new BaselineDiffReport(
            entries.Count,
            observedRelPaths.Count,
            missing,
            extra,
            changedLen,
            changedTime,
            changedHash);
    }

    public static void AssertClean(string kspRootDir, string baselineJsonPath)
    {
        var report = Verify(kspRootDir, baselineJsonPath);
        if (!report.IsClean)
        {
            throw new XunitException(
                $"Protected baseline violation detected! {report.FormatSummary()}\n" +
                $"Missing: [{string.Join(", ", report.MissingFiles.Take(10))}]\n" +
                $"Extra: [{string.Join(", ", report.ExtraFiles.Take(10))}]\n" +
                $"ChangedLength: [{string.Join(", ", report.ChangedLengthFiles.Take(10))}]\n" +
                $"ChangedTime: [{string.Join(", ", report.ChangedTimestampFiles.Take(10))}]\n" +
                $"ChangedHash: [{string.Join(", ", report.ChangedHashFiles.Take(10))}]");
        }
    }

    public static string ComputeSha256Hex(string filePath)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var sha = SHA256.Create();
        var hash = sha.ComputeHash(fs);
        return Convert.ToHexString(hash);
    }

    private static bool TimestampsMatch(string expectedIso, DateTime actualUtc)
    {
        if (DateTime.TryParse(expectedIso, null, System.Globalization.DateTimeStyles.RoundtripKind, out var expectedDt))
        {
            var diff = Math.Abs((expectedDt.ToUniversalTime() - actualUtc.ToUniversalTime()).TotalMilliseconds);
            return diff < 2.0;
        }
        return string.Equals(expectedIso, actualUtc.ToString("O"), StringComparison.Ordinal);
    }

    private static string NormalizeRelPath(string path) =>
        path.Replace('/', '\\').TrimStart('\\');
}
