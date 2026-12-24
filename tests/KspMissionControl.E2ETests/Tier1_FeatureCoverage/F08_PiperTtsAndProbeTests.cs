using KspMissionControl.E2ETests.Infrastructure;
using Xunit;

namespace KspMissionControl.E2ETests.Tier1_FeatureCoverage;

[Trait("Tier", "Tier1")]
[Trait("Feature", "F08")]
public sealed class F08_PiperTtsAndProbeTests
{
    [Fact]
    public async Task T1_F08_StartupLogs_RecordExplicitTtsNpuProbeResult()
    {
        await using var companion = await CompanionHarness.StartServeAsync();
        var logs = companion.CombinedOutput;

        Assert.Contains("TTS", logs, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("NPU", logs, StringComparison.OrdinalIgnoreCase);
        Assert.True(
            logs.Contains("probe", StringComparison.OrdinalIgnoreCase) ||
            logs.Contains("fallback", StringComparison.OrdinalIgnoreCase) ||
            logs.Contains("SherpaOnnx", StringComparison.OrdinalIgnoreCase) ||
            logs.Contains("active on NPU", StringComparison.OrdinalIgnoreCase),
            $"Expected explicit TTS NPU probe diagnostic in Companion logs:\n{logs}");
    }

    [Fact]
    public async Task T1_F08_HealthEndpoint_ExposesTtsDeviceAndValidFallbackReason()
    {
        await using var companion = await CompanionHarness.StartServeAsync();
        var health = await companion.Client.GetHealthAsync();

        Assert.Contains(health.TtsDevice, new[] { "NPU", "CPU" }, StringComparer.OrdinalIgnoreCase);
        if (string.Equals(health.TtsDevice, "CPU", StringComparison.OrdinalIgnoreCase))
        {
            Assert.False(
                string.IsNullOrWhiteSpace(health.TtsFallbackReason),
                "When TtsDevice is CPU, TtsFallbackReason must document why NPU TTS probe fell back.");
        }
    }

    [Fact]
    public async Task T1_F08_MissionControlAndKerbal_ProduceDistinctVoiceTimbres()
    {
        await using var companion = await CompanionHarness.StartServeAsync();
        await companion.Client.PostConfigAsync(new CompanionConfigUpdateDto
        {
            Language = "de",
            IdleChatterEnabled = false,
            AmbienceEnabled = false,
            MasterVolume = 1.0f,
            VoiceVolume = 1.0f
        });

        // Probe / Mission Control speech
        var capSnap = ContractValidator.CreateSampleTelemetry(isManned: false, crewNames: [], situation: "ORBITING");
        await companion.Client.PostTelemetryAsync(capSnap);
        await companion.Client.PostEventAsync(new FlightEventRequestDto
        {
            EventType = "OrbitAchieved",
            TelemetrySnapshot = capSnap,
            Details = "Mission Control orbit confirmation"
        });
        var sub1 = await companion.Client.WaitForNewSubtitlesAsync(0, 1, TimeSpan.FromSeconds(45));
        var wavs1 = await companion.WaitForWavFilesAsync(1, TimeSpan.FromSeconds(15));
        long cursor = sub1[^1].Id;

        var jebSnap = ContractValidator.CreateSampleTelemetry(isManned: true, crewNames: ["Jebediah Kerman"], situation: "FLYING");
        await companion.Client.PostTelemetryAsync(jebSnap);
        var jebSubs = new List<SubtitleItemDto>();
        foreach (var evt in new[] { "Launch", "StageSeparation", "MaxQ" })
        {
            await companion.Client.PostEventAsync(new FlightEventRequestDto
            {
                EventType = evt,
                TelemetrySnapshot = jebSnap,
                Details = $"Jeb {evt}"
            });
            var batch = await companion.Client.WaitForNewSubtitlesAsync(cursor, 1, TimeSpan.FromSeconds(45));
            jebSubs.AddRange(batch);
            cursor = batch[^1].Id;
            if (jebSubs.Any(s => ContractValidator.IsKerbalRole(s.SpeakerRole)))
                break;
            await Task.Delay(3200);
        }

        Assert.Contains(jebSubs, s => ContractValidator.IsKerbalRole(s.SpeakerRole));
        var wavs2 = await companion.WaitForWavFilesAsync(wavs1.Count + jebSubs.Count, TimeSpan.FromSeconds(20));

        string? capWav = null;
        foreach (var w in wavs1)
        {
            var r = await SpectralAnalyzer.AnalyzeFileAsync(w);
            if (r.VoicedFrameRatio >= 0.10)
                capWav = w;
        }
        Assert.NotNull(capWav);

        string? jebWav = null;
        var newWavs = wavs2.Skip(wavs1.Count).ToArray();
        for (int idx = 0; idx < jebSubs.Count && idx < newWavs.Length; idx++)
        {
            if (!ContractValidator.IsKerbalRole(jebSubs[idx].SpeakerRole))
                continue;
            var r = await SpectralAnalyzer.AnalyzeFileAsync(newWavs[idx]);
            if (r.VoicedFrameRatio >= 0.10)
            {
                jebWav = newWavs[idx];
                break;
            }
        }
        jebWav ??= newWavs.Last();

        var capReport = await SpectralAnalyzer.AnalyzeFileAsync(capWav!);
        var jebReport = await SpectralAnalyzer.AnalyzeFileAsync(jebWav);

        Assert.True(
            Math.Abs(jebReport.SpectralCentroidHz - capReport.SpectralCentroidHz) >= 60.0 ||
            Math.Abs(jebReport.EstimatedF0Hz - capReport.EstimatedF0Hz) >= 15.0,
            $"MissionControl and Kerbal voices should have distinct timbres/pitches. CapCentroid={capReport.SpectralCentroidHz:F1}, JebCentroid={jebReport.SpectralCentroidHz:F1}, CapF0={capReport.EstimatedF0Hz:F1}, JebF0={jebReport.EstimatedF0Hz:F1}");
    }

    [Fact]
    public async Task T1_F08_JebAndValentina_ProduceDistinctGenderPitchProfiles()
    {
        await using var companion = await CompanionHarness.StartServeAsync();
        await companion.Client.PostConfigAsync(new CompanionConfigUpdateDto
        {
            Language = "en",
            IdleChatterEnabled = false,
            AmbienceEnabled = false,
            MasterVolume = 1.0f,
            VoiceVolume = 1.0f
        });

        var jebSnap = ContractValidator.CreateSampleTelemetry(isManned: true, crewNames: ["Jebediah Kerman"]);
        await companion.Client.PostTelemetryAsync(jebSnap);
        await companion.Client.PostEventAsync(new FlightEventRequestDto { EventType = "Launch", TelemetrySnapshot = jebSnap, Details = "Jeb call" });
        var sub1 = await companion.Client.WaitForNewSubtitlesAsync(0, 1, TimeSpan.FromSeconds(45));
        var w1 = await companion.WaitForWavFilesAsync(1, TimeSpan.FromSeconds(15));

        await Task.Delay(3200);
        var valSnap = ContractValidator.CreateSampleTelemetry(isManned: true, crewNames: ["Valentina Kerman"]);
        await companion.Client.PostTelemetryAsync(valSnap);
        await companion.Client.PostEventAsync(new FlightEventRequestDto { EventType = "OrbitAchieved", TelemetrySnapshot = valSnap, Details = "Valentina call" });
        var sub2 = await companion.Client.WaitForNewSubtitlesAsync(sub1[^1].Id, 1, TimeSpan.FromSeconds(45));
        var w2 = await companion.WaitForWavFilesAsync(w1.Count + 1, TimeSpan.FromSeconds(15));

        var jebRep = await SpectralAnalyzer.AnalyzeFileAsync(w1.Last());
        var valRep = await SpectralAnalyzer.AnalyzeFileAsync(w2.Last());

        Assert.True(
            Math.Abs(valRep.EstimatedF0Hz - jebRep.EstimatedF0Hz) >= 10.0 ||
            Math.Abs(valRep.SpectralCentroidHz - jebRep.SpectralCentroidHz) >= 50.0,
            $"Jeb ({jebRep.EstimatedF0Hz:F1} Hz / {jebRep.SpectralCentroidHz:F0} Hz) and Valentina ({valRep.EstimatedF0Hz:F1} Hz / {valRep.SpectralCentroidHz:F0} Hz) should differ in pitch/timbre.");
    }

    [Fact]
    public async Task T1_F08_SpanishSynthesis_ProducesNonEmptySpeechAbove1s()
    {
        await using var companion = await CompanionHarness.StartServeAsync();
        var snap = ContractValidator.CreateSampleTelemetry(isManned: true, crewNames: ["Jebediah Kerman"]);
        await companion.Client.PostTelemetryAsync(snap);
        await companion.Client.PostEventAsync(new FlightEventRequestDto
        {
            EventType = "OrbitAchieved",
            TelemetrySnapshot = snap,
            Details = "Circularization complete"
        });

        var items = await companion.Client.WaitForNewSubtitlesAsync(0, 1, TimeSpan.FromSeconds(45));
        var wavs = await companion.WaitForWavFilesAsync(1, TimeSpan.FromSeconds(15));
        var report = await SpectralAnalyzer.AnalyzeFileAsync(wavs[0]);

        Assert.True(report.DurationSec >= 1.0, $"Expected speech WAV >= 1.0s, got {report.DurationSec:F2}s");
        Assert.True(report.VoicedFrameRatio >= 0.10, $"Expected voiced speech frames >= 10%, got {report.VoicedFrameRatio:P1}");
        Assert.False(string.IsNullOrWhiteSpace(items[0].SpanishText));
    }
}
