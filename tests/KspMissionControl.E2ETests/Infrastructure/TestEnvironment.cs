using Xunit.Sdk;

namespace KspMissionControl.E2ETests.Infrastructure;

public static class TestEnvironment
{
    private const string DefaultKspDir = @"C:\Program Files (x86)\Steam\steamapps\common\Kerbal Space Program";
    private static string DefaultBaselineJson => Path.Combine(RepoRoot, "tests", "KspMissionControl.E2ETests", "protected_baseline.json");
    private static string DefaultFfmpegBinDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WinGet", "Links");

    public static string RepoRoot { get; } = ResolveRepoRoot();

    public static string ReferenceAudioDir =>
        Path.Combine(AppContext.BaseDirectory, "ReferenceAudio");

    public static string KspDir =>
        GetEnvOrDefault("KMC_KSP_DIR", DefaultKspDir);

    public static string ProtectedBaselineJsonPath =>
        GetEnvOrDefault("KMC_PROTECTED_BASELINE_JSON", DefaultBaselineJson);

    public static string EvidenceDir =>
        GetEnvOrDefault("KMC_EVIDENCE_DIR", Path.Combine(RepoRoot, "tests", "KspMissionControl.E2ETests", "TestResults", "AudioEvidence"));

    public static string CreateRunScratchDir(string prefix = "run")
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(prefix.Select(c => char.IsWhiteSpace(c) || invalid.Contains(c) ? '_' : c).ToArray()).Trim('_');
        if (string.IsNullOrEmpty(cleaned))
            cleaned = "run";
        if (cleaned.Length > 16)
            cleaned = cleaned[..16];

        var dir = Path.Combine(AppContext.BaseDirectory, "_e2e_runs", $"{cleaned}_{DateTime.UtcNow:yyyyMMdd_HHmmss}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    public static async Task DeleteDirectoryRecursiveAsync(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
            return;

        for (int attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                if (!Directory.Exists(path))
                    return;

                foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
                {
                    try
                    {
                        var attrs = File.GetAttributes(file);
                        if ((attrs & FileAttributes.ReadOnly) != 0)
                            File.SetAttributes(file, attrs & ~FileAttributes.ReadOnly);
                    }
                    catch
                    {
                        // Ignore transient handle during attribute clear
                    }
                }

                Directory.Delete(path, recursive: true);
                return;
            }
            catch
            {
                if (attempt < 4)
                    await Task.Delay(100);
            }
        }
    }

    public static string RequireReferenceAudioDir()
    {
        if (!Directory.Exists(ReferenceAudioDir))
            throw new XunitException($"ReferenceAudio directory not found at '{ReferenceAudioDir}'.");
        return ReferenceAudioDir;
    }

    public static string RequireKspDir()
    {
        if (!Directory.Exists(KspDir))
            throw new XunitException($"KSP directory not found at '{KspDir}' (set KMC_KSP_DIR to override).");
        return KspDir;
    }

    public static string RequireBaselineJson()
    {
        if (!File.Exists(ProtectedBaselineJsonPath))
            throw new XunitException($"protected_baseline.json not found at '{ProtectedBaselineJsonPath}' (set KMC_PROTECTED_BASELINE_JSON to override).");
        return ProtectedBaselineJsonPath;
    }

    public static string RequireFfprobe()
    {
        var probed = ProbeTool("KMC_FFPROBE_PATH", "ffprobe.exe", Path.Combine(DefaultFfmpegBinDir, "ffprobe.exe"));
        if (probed is null)
            throw new XunitException($"ffprobe.exe not found in KMC_FFPROBE_PATH, PATH, or '{DefaultFfmpegBinDir}'.");
        return probed;
    }

    public static string RequireFfmpeg()
    {
        var probed = ProbeTool("KMC_FFMPEG_PATH", "ffmpeg.exe", Path.Combine(DefaultFfmpegBinDir, "ffmpeg.exe"));
        if (probed is null)
            throw new XunitException($"ffmpeg.exe not found in KMC_FFMPEG_PATH, PATH, or '{DefaultFfmpegBinDir}'.");
        return probed;
    }

    public static string RequireCompanionExe()
    {
        var env = Environment.GetEnvironmentVariable("KMC_COMPANION_EXE");
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(env))
            candidates.Add(env);

        candidates.Add(Path.Combine(KspDir, "GameData", "KerbalMissionControl", "PluginData", "Companion", "KspMissionControl.Companion.exe"));
        candidates.Add(Path.Combine(RepoRoot, "src", "KspMissionControl.Companion", "bin", "Release", "net8.0", "win-x64", "publish", "KspMissionControl.Companion.exe"));
        candidates.Add(Path.Combine(RepoRoot, "src", "KspMissionControl.Companion", "bin", "Release", "net8.0", "win-x64", "KspMissionControl.Companion.exe"));
        candidates.Add(Path.Combine(RepoRoot, "src", "KspMissionControl.Companion", "bin", "Debug", "net8.0", "win-x64", "KspMissionControl.Companion.exe"));
        candidates.Add(Path.Combine(RepoRoot, "src", "KspMissionControl.Companion", "bin", "Debug", "net8.0", "KspMissionControl.Companion.exe"));

        foreach (var path in candidates)
        {
            if (File.Exists(path))
                return path;
        }

        throw new XunitException(
            "KspMissionControl.Companion.exe not found. Set KMC_COMPANION_EXE or build/install Companion. Probed:\n - " +
            string.Join("\n - ", candidates));
    }

    public static string RequireBridgeDll()
    {
        var env = Environment.GetEnvironmentVariable("KMC_BRIDGE_DLL");
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(env))
            candidates.Add(env);

        candidates.Add(Path.Combine(KspDir, "GameData", "KerbalMissionControl", "Plugins", "KspMissionControl.Bridge.dll"));
        candidates.Add(Path.Combine(RepoRoot, "src", "KspMissionControl.Bridge", "bin", "Release", "net472", "KspMissionControl.Bridge.dll"));
        candidates.Add(Path.Combine(RepoRoot, "src", "KspMissionControl.Bridge", "bin", "Debug", "net472", "KspMissionControl.Bridge.dll"));
        candidates.Add(Path.Combine(RepoRoot, "src", "KspMissionControl.Bridge", "bin", "Release", "KspMissionControl.Bridge.dll"));
        candidates.Add(Path.Combine(RepoRoot, "src", "KspMissionControl.Bridge", "bin", "Debug", "KspMissionControl.Bridge.dll"));

        foreach (var path in candidates)
        {
            if (File.Exists(path))
                return path;
        }

        throw new XunitException(
            "KspMissionControl.Bridge.dll not found. Set KMC_BRIDGE_DLL or build/install Bridge. Probed:\n - " +
            string.Join("\n - ", candidates));
    }

    public static string RequireModelsDir()
    {
        var env = Environment.GetEnvironmentVariable("KMC_MODELS_DIR");
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(env))
            candidates.Add(env);

        candidates.Add(Path.Combine(KspDir, "GameData", "KerbalMissionControl", "PluginData", "Companion", "models"));
        candidates.Add(Path.Combine(RepoRoot, ".models"));

        foreach (var path in candidates)
        {
            if (Directory.Exists(path) && Directory.EnumerateFileSystemEntries(path).Any())
                return path;
        }

        throw new XunitException(
            "Models directory not found or empty. Set KMC_MODELS_DIR or run Companion --setup. Probed:\n - " +
            string.Join("\n - ", candidates));
    }

    private static string ResolveRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "KspMissionControl.sln")) ||
                Directory.Exists(Path.Combine(dir.FullName, "tests", "KspMissionControl.E2ETests")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }
        return Directory.GetCurrentDirectory();
    }

    private static string GetEnvOrDefault(string name, string fallback)
    {
        var value = Environment.GetEnvironmentVariable(name);
        return string.IsNullOrWhiteSpace(value) ? fallback : value;
    }

    private static string? ProbeTool(string envVar, string exeName, string fallbackFullPath)
    {
        var env = Environment.GetEnvironmentVariable(envVar);
        if (!string.IsNullOrWhiteSpace(env) && File.Exists(env))
            return env;

        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            foreach (var segment in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                var candidate = Path.Combine(segment.Trim(), exeName);
                if (File.Exists(candidate))
                    return candidate;
            }
        }

        return File.Exists(fallbackFullPath) ? fallbackFullPath : null;
    }
}
