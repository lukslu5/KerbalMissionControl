using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;

namespace KspMissionControl.Companion.Setup;

public sealed record ModelFileSpec(
    string RelativePath,
    string DownloadUrl,
    long ExpectedSizeBytes,
    string? ExpectedSha256Hex = null,
    bool IsRequired = true);

public sealed record LlmModelSpec(
    string Id,
    string RepoId,
    string RelativeFolder,
    IReadOnlyList<ModelFileSpec> Files);

public sealed record TtsVoiceSpec(
    string Id,
    string DisplayName,
    string RelativeFolder,
    string OnnxFileName,
    long ExpectedOnnxSizeBytes,
    string ExpectedOnnxSha256Hex,
    string ArchiveUrl,
    long ArchiveSizeBytes,
    string ArchiveSha256Hex,
    string? MirrorBaseUrl = null,
    int SampleRate = 22050,
    int SpeakerCount = 1);

public static class ModelPaths
{
    public const string AppFolderName = "KerbalMissionControl";
    public const string DefaultKspRoot = @"C:\Program Files (x86)\Steam\steamapps\common\Kerbal Space Program";

    public static string ResolveDefaultCompanionDir()
    {
        string? envKsp = Environment.GetEnvironmentVariable("KMC_KSP_DIR");
        if (!string.IsNullOrWhiteSpace(envKsp))
        {
            return Path.GetFullPath(Path.Combine(envKsp.Trim(), "GameData", "KerbalMissionControl", "PluginData", "Companion"));
        }

        string baseDir = Path.GetFullPath(AppContext.BaseDirectory)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string expectedSuffix = Path.Combine("PluginData", "Companion");
        if (baseDir.EndsWith(expectedSuffix, StringComparison.OrdinalIgnoreCase))
        {
            return baseDir;
        }

        if (Directory.Exists(DefaultKspRoot))
        {
            return Path.GetFullPath(Path.Combine(DefaultKspRoot, "GameData", "KerbalMissionControl", "PluginData", "Companion"));
        }

        return baseDir;
    }

    public static string ResolveModelsDir(string? modelsDir = null)
    {
        if (!string.IsNullOrWhiteSpace(modelsDir))
        {
            return Path.GetFullPath(modelsDir.Trim());
        }

        return Path.GetFullPath(Path.Combine(ResolveDefaultCompanionDir(), "models"));
    }

    public static string ResolveCacheDir(string? cacheDir = null)
    {
        if (!string.IsNullOrWhiteSpace(cacheDir))
        {
            return Path.GetFullPath(cacheDir.Trim());
        }

        return Path.GetFullPath(Path.Combine(ResolveDefaultCompanionDir(), "ov_cache"));
    }

    public static string GetLlmDir(string modelsDir, LlmModelSpec? llm = null)
    {
        LlmModelSpec spec = llm ?? ModelManifest.DefaultLlm;
        return Path.Combine(ResolveModelsDir(modelsDir), spec.RelativeFolder);
    }

    public static string GetTtsRootDir(string modelsDir)
    {
        return Path.Combine(ResolveModelsDir(modelsDir), "tts");
    }

    public static string GetVoiceDir(string modelsDir, TtsVoiceSpec voice)
    {
        ArgumentNullException.ThrowIfNull(voice);
        return Path.Combine(ResolveModelsDir(modelsDir), voice.RelativeFolder);
    }

    public static string ToNativePath(string path, int maxSafeLength = 200)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return path;
        }

        string full = Path.GetFullPath(path.Trim());
        if (!OperatingSystem.IsWindows() || full.Length < maxSafeLength)
        {
            return full;
        }

        // Native C/C++ libraries (OpenVINO, SherpaOnnx, espeak-ng) can fail or access-violate when
        // model/cache paths or nested assets inside them reach Windows MAX_PATH (260).
        // Query Windows 8.3 short path via \\?\ so even >260-char paths compact cleanly when supported.
        string extended = full.StartsWith(@"\\?\", StringComparison.Ordinal)
            ? full
            : (full.StartsWith(@"\\", StringComparison.Ordinal)
                ? @"\\?\UNC\" + full.Substring(2)
                : @"\\?\" + full);

        uint required = GetShortPathNameW(extended, null, 0);
        if (required == 0)
        {
            return full;
        }

        var buffer = new char[required];
        uint written = GetShortPathNameW(extended, buffer, required);
        if (written == 0 || written >= required)
        {
            return full;
        }

        string shortPath = new string(buffer, 0, (int)written);
        if (shortPath.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
        {
            shortPath = @"\\" + shortPath.Substring(@"\\?\UNC\".Length);
        }
        else if (shortPath.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            shortPath = shortPath.Substring(4);
        }

        return shortPath;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetShortPathNameW(
        string lpszLongPath,
        [Out] char[]? lpszShortPath,
        uint cchBuffer);
}

public sealed class ModelManifest
{
    public const string QwenRepoId = "OpenVINO/Qwen2.5-1.5B-Instruct-int4-ov";
    private const string QwenBaseUrl = "https://huggingface.co/OpenVINO/Qwen2.5-1.5B-Instruct-int4-ov/resolve/main";
    private const string SherpaReleaseBase = "https://github.com/k2-fsa/sherpa-onnx/releases/download/tts-models";
    private const string HfMirrorBase = "https://huggingface.co/csukuangfj";

    public static readonly IReadOnlyList<string> RequiredEspeakFiles =
    [
        "phontab",
        "phonindex",
        "phondata",
        "intonations",
        "es_dict"
    ];

    public static LlmModelSpec DefaultLlm { get; } = new(
        Id: "Qwen2.5-1.5B-Instruct-int4-ov",
        RepoId: QwenRepoId,
        RelativeFolder: Path.Combine("llm", "Qwen2.5-1.5B-Instruct-int4-ov"),
        Files:
        [
            new ModelFileSpec(
                "openvino_model.bin",
                $"{QwenBaseUrl}/openvino_model.bin",
                909_864_660L,
                "c06a0c7346e6cad8dea0cdf3f0e11f4f5d3dbc49fa79366b867d17cba7a1c73d"),
            new ModelFileSpec(
                "openvino_model.xml",
                $"{QwenBaseUrl}/openvino_model.xml",
                2_435_810L,
                "1a63bd4be7ae756e5780ba4aa3b686bef24dd953a2e268e0a8688251146287a5"),
            new ModelFileSpec(
                "openvino_tokenizer.bin",
                $"{QwenBaseUrl}/openvino_tokenizer.bin",
                5_588_628L,
                "03c324c45a915c87e03c095b739c567371e5e5e131bf13b2052ac9e659b582cc"),
            new ModelFileSpec(
                "openvino_tokenizer.xml",
                $"{QwenBaseUrl}/openvino_tokenizer.xml",
                25_114L,
                "d9fb3aa2b2443743ea4d901c8ba102ae910493725a995cfd4153f88159227805"),
            new ModelFileSpec(
                "openvino_detokenizer.bin",
                $"{QwenBaseUrl}/openvino_detokenizer.bin",
                2_189_639L,
                "3ca47601554a3b871c1e45e8f31aa6e17d726365c075fb430d1a2089484ae8d6"),
            new ModelFileSpec(
                "openvino_detokenizer.xml",
                $"{QwenBaseUrl}/openvino_detokenizer.xml",
                9_594L,
                "67c5512e44c82c23d29cc29ecb1b3377f6d8c3818b7fa8564e97d06963ba6dc6"),
            new ModelFileSpec(
                "tokenizer.json",
                $"{QwenBaseUrl}/tokenizer.json",
                11_421_896L,
                "9c5ae00e602b8860cbd784ba82a8aa14e8feecec692e7076590d014d7b7fdafa"),
            new ModelFileSpec(
                "tokenizer_config.json",
                $"{QwenBaseUrl}/tokenizer_config.json",
                7_336L,
                "57fea41fa99fce34f91450643e48b3bfbb078c32c6831a3c06834f122c200510"),
            new ModelFileSpec(
                "generation_config.json",
                $"{QwenBaseUrl}/generation_config.json",
                242L,
                "722a06091ec871c6cbc3dda5412f294267bcd5d9310f4ffbef1d358000dd3bfc"),
            new ModelFileSpec(
                "config.json",
                $"{QwenBaseUrl}/config.json",
                772L,
                "02fec3fa03044d99b25edb12b59102a9301f365be9ae6e0995d45be0c4a188ee"),
            new ModelFileSpec(
                "special_tokens_map.json",
                $"{QwenBaseUrl}/special_tokens_map.json",
                613L,
                "76862e765266b85aa9459767e33cbaf13970f327a0e88d1c65846c2ddd3a1ecd"),
            new ModelFileSpec(
                "added_tokens.json",
                $"{QwenBaseUrl}/added_tokens.json",
                605L,
                "58b54bbe36fc752f79a24a271ef66a0a0830054b4dfad94bde757d851968060b"),
            new ModelFileSpec(
                "vocab.json",
                $"{QwenBaseUrl}/vocab.json",
                2_776_833L,
                "ca10d7e9fb3ed18575dd1e277a2579c16d108e32f27439684afa0e10b1440910"),
            new ModelFileSpec(
                "merges.txt",
                $"{QwenBaseUrl}/merges.txt",
                1_671_853L,
                "8831e4f1a044471340f7c0a83d7bd71306a5b867e95fd870f74d0c5308a904d5")
        ]);

    public static IReadOnlyList<TtsVoiceSpec> DefaultVoices { get; } =
    [
        new TtsVoiceSpec(
            Id: "vits-piper-es_ES-davefx-medium",
            DisplayName: "Spanish CapCom (davefx)",
            RelativeFolder: Path.Combine("tts", "vits-piper-es_ES-davefx-medium"),
            OnnxFileName: "es_ES-davefx-medium.onnx",
            ExpectedOnnxSizeBytes: 63_149_192L,
            ExpectedOnnxSha256Hex: "6826f9ac3fb4aac5c89c597f76ff32e84e7a0dea9469a6f18d1d387b696163eb",
            ArchiveUrl: $"{SherpaReleaseBase}/vits-piper-es_ES-davefx-medium.tar.bz2",
            ArchiveSizeBytes: 67_184_952L,
            ArchiveSha256Hex: "a3f6beb54a9cb893279f72978a22f807a4d9fc9c7848157b524d5cc7b7f58b22",
            MirrorBaseUrl: $"{HfMirrorBase}/vits-piper-es_ES-davefx-medium/resolve/main",
            SampleRate: 22050,
            SpeakerCount: 1),
        new TtsVoiceSpec(
            Id: "vits-piper-es_ES-sharvard-medium",
            DisplayName: "Spanish Crew Multi (sharvard)",
            RelativeFolder: Path.Combine("tts", "vits-piper-es_ES-sharvard-medium"),
            OnnxFileName: "es_ES-sharvard-medium.onnx",
            ExpectedOnnxSizeBytes: 76_682_531L,
            ExpectedOnnxSha256Hex: "b1281e1c9d9ddd2c4c509d85b97f75ac70d28dfc0fc784c6699af7ec21866417",
            ArchiveUrl: $"{SherpaReleaseBase}/vits-piper-es_ES-sharvard-medium.tar.bz2",
            ArchiveSizeBytes: 80_318_184L,
            ArchiveSha256Hex: "b30a7a83df0518f0ee1c7039506648cade99f1f9b498fc49ed2ced2e2536bb5a",
            MirrorBaseUrl: $"{HfMirrorBase}/vits-piper-es_ES-sharvard-medium/resolve/main",
            SampleRate: 22050,
            SpeakerCount: 2),
        new TtsVoiceSpec(
            Id: "vits-piper-es_MX-ald-medium",
            DisplayName: "Spanish Pilot Male (ald)",
            RelativeFolder: Path.Combine("tts", "vits-piper-es_MX-ald-medium"),
            OnnxFileName: "es_MX-ald-medium.onnx",
            ExpectedOnnxSizeBytes: 63_149_200L,
            ExpectedOnnxSha256Hex: "b8198f4e0495029a686db2f7a7cb70bd4b3d6fe4300e3ee743d8a82602194389",
            ArchiveUrl: $"{SherpaReleaseBase}/vits-piper-es_MX-ald-medium.tar.bz2",
            ArchiveSizeBytes: 67_196_497L,
            ArchiveSha256Hex: "c60cf7bc853eb01a875fba0756523fecf9d9f46c763b19785d223fc981fb4fb6",
            MirrorBaseUrl: $"{HfMirrorBase}/vits-piper-es_MX-ald-medium/resolve/main",
            SampleRate: 22050,
            SpeakerCount: 1),
        new TtsVoiceSpec(
            Id: "vits-piper-es_MX-claude-high",
            DisplayName: "Spanish Pilot Female (claude)",
            RelativeFolder: Path.Combine("tts", "vits-piper-es_MX-claude-high"),
            OnnxFileName: "es_MX-claude-high.onnx",
            ExpectedOnnxSizeBytes: 62_949_322L,
            ExpectedOnnxSha256Hex: "6b7a54f5fcc8c9ce3788cd308a26cfa429ad025cdff4a7a6c34d025d0d229341",
            ArchiveUrl: $"{SherpaReleaseBase}/vits-piper-es_MX-claude-high.tar.bz2",
            ArchiveSizeBytes: 67_207_890L,
            ArchiveSha256Hex: "ec33fb689c248fe64810aab564cba97babf0f506672cfd404928d46e751a4721",
            MirrorBaseUrl: $"{HfMirrorBase}/vits-piper-es_MX-claude-high/resolve/main",
            SampleRate: 22050,
            SpeakerCount: 1)
    ];

    public static ModelManifest Default { get; } = new(DefaultLlm, DefaultVoices);

    public ModelManifest(LlmModelSpec llm, IReadOnlyList<TtsVoiceSpec> voices)
    {
        Llm = llm ?? throw new ArgumentNullException(nameof(llm));
        Voices = voices ?? throw new ArgumentNullException(nameof(voices));
    }

    public LlmModelSpec Llm { get; }

    public IReadOnlyList<TtsVoiceSpec> Voices { get; }
}
