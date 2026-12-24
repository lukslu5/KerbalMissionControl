using System.Text;
using System.Text.Json;

namespace KspMissionControl.E2ETests.Infrastructure;

public sealed record EvidenceReferenceClip
{
    public string File { get; init; } = string.Empty;
    public string Category { get; init; } = string.Empty;
    public SpectralReport Metrics { get; init; } = new();
}

public sealed record EvidenceGeneratedClip
{
    public string ScenarioTag { get; init; } = string.Empty;
    public string WavPath { get; init; } = string.Empty;
    public string Speaker { get; init; } = string.Empty;
    public string SpeakerRole { get; init; } = string.Empty;
    public string CommNetState { get; init; } = string.Empty;
    public string DisplayLanguage { get; init; } = string.Empty;
    public string TextDe { get; init; } = string.Empty;
    public string TextEn { get; init; } = string.Empty;
    public string SpanishText { get; init; } = string.Empty;
    public string TtsDevice { get; init; } = string.Empty;
    public SpectralReport Metrics { get; init; } = new();
}

public sealed record EvidenceComparisonRow
{
    public string Dimension { get; init; } = string.Empty;
    public string ChattererBaseline { get; init; } = string.Empty;
    public double KmcMeasured { get; init; }
    public string Threshold { get; init; } = string.Empty;
    public bool Passed { get; init; }
}

public sealed record EvidenceManifest
{
    public string SchemaVersion { get; init; } = "1.0";
    public string GeneratedUtc { get; init; } = DateTime.UtcNow.ToString("O");
    public string FfprobeVersion { get; init; } = string.Empty;
    public IReadOnlyList<EvidenceReferenceClip> ReferenceClips { get; init; } = [];
    public IReadOnlyList<EvidenceGeneratedClip> GeneratedClips { get; init; } = [];
    public IReadOnlyList<EvidenceComparisonRow> ReferenceComparisonTable { get; init; } = [];
    public bool AllChecksPassed { get; init; }
}

public static class EvidenceBundleWriter
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    public static string SerializeManifest(EvidenceManifest manifest) =>
        JsonSerializer.Serialize(manifest, JsonOptions);

    public static EvidenceManifest DeserializeManifest(string json) =>
        JsonSerializer.Deserialize<EvidenceManifest>(json, JsonOptions)
        ?? throw new InvalidOperationException("Failed to deserialize EvidenceManifest.");

    public static (string ManifestPath, string MarkdownReportPath) WriteBundle(
        string outputDir,
        EvidenceManifest manifest)
    {
        Directory.CreateDirectory(outputDir);
        var manifestPath = Path.Combine(outputDir, "evidence_manifest.json");
        var reportPath = Path.Combine(outputDir, "audio_comparison_report.md");

        File.WriteAllText(manifestPath, SerializeManifest(manifest), Encoding.UTF8);
        File.WriteAllText(reportPath, RenderMarkdownReport(manifest), Encoding.UTF8);

        return (manifestPath, reportPath);
    }

    public static string RenderMarkdownReport(EvidenceManifest manifest)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# Kerbal Mission Control vs Chatterer — Audio Spectral Comparison Report");
        sb.AppendLine();
        sb.AppendLine($"- **Generated (UTC)**: `{manifest.GeneratedUtc}`");
        sb.AppendLine($"- **ffprobe**: `{manifest.FfprobeVersion}`");
        sb.AppendLine($"- **Overall Parity Status**: `{(manifest.AllChecksPassed ? "PASS" : "FAIL")}`");
        sb.AppendLine();

        sb.AppendLine("## 1. Chatterer Reference Baseline Clips");
        sb.AppendLine();
        sb.AppendLine("| Clip | Category | Dur (s) | 300-3000 Hz | <300 Hz | >3500 Hz Rolloff (dB) | RMS (dBFS) | Centroid (Hz) | Peak (Hz) |");
        sb.AppendLine("|---|---|---:|---:|---:|---:|---:|---:|---:|");
        foreach (var r in manifest.ReferenceClips)
        {
            var m = r.Metrics;
            sb.AppendLine($"| `{r.File}` | {r.Category} | {m.DurationSec:F2} | {m.BandEnergy300To3000:P1} | {m.BandEnergyLt300:P1} | {m.HighFreqRolloffDb:F1} | {m.ActiveRmsDbfs:F1} | {m.SpectralCentroidHz:F0} | {m.PeakFrequencyHz:F0} |");
        }
        sb.AppendLine();

        sb.AppendLine("## 2. Generated KMC Companion Clips");
        sb.AppendLine();
        sb.AppendLine("| Scenario | Speaker (Role) | CommNet | Dur (s) | 300-3000 Hz | <300 Hz | Rolloff (dB) | Active RMS | Intro/Outro Quindar (Hz) | F0 (Hz) | Reversal Ratio |");
        sb.AppendLine("|---|---|---|---:|---:|---:|---:|---:|---|---:|---:|");
        foreach (var g in manifest.GeneratedClips)
        {
            var m = g.Metrics;
            var qStr = $"{(m.IntroQuindar.Detected ? $"{m.IntroQuindar.PeakHz:F0}" : "-")}/{(m.OutroQuindar.Detected ? $"{m.OutroQuindar.PeakHz:F0}" : "-")}";
            sb.AppendLine($"| `{g.ScenarioTag}` | {g.Speaker} ({g.SpeakerRole}) | {g.CommNetState} | {m.DurationSec:F2} | {m.BandEnergy300To3000:P1} | {m.BandEnergyLt300:P1} | {m.HighFreqRolloffDb:F1} | {m.ActiveRmsDbfs:F1} | {qStr} | {m.EstimatedF0Hz:F0} | {m.ReversalAsymmetryRatio:F2} |");
        }
        sb.AppendLine();

        sb.AppendLine("## 3. Parity Threshold Matrix");
        sb.AppendLine();
        sb.AppendLine("| Dimension | Chatterer Baseline | KMC Measured | Threshold | Result |");
        sb.AppendLine("|---|---|---:|---|---|");
        foreach (var row in manifest.ReferenceComparisonTable)
        {
            sb.AppendLine($"| `{row.Dimension}` | {row.ChattererBaseline} | {row.KmcMeasured:F3} | {row.Threshold} | {(row.Passed ? "PASS" : "FAIL")} |");
        }

        return sb.ToString();
    }
}
