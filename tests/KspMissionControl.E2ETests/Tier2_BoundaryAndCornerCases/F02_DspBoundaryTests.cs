using KspMissionControl.E2ETests.Infrastructure;
using Xunit;

namespace KspMissionControl.E2ETests.Tier2_BoundaryAndCornerCases;

[Trait("Tier", "Tier2")]
[Trait("Feature", "F02")]
public sealed class F02_DspBoundaryTests
{
    [Fact]
    public async Task T2_F02_VeryShortSpanishUtterance_StillCompletesWithoutNaN()
    {
        await using var companion = await CompanionHarness.StartServeAsync();
        var snap = ContractValidator.CreateSampleTelemetry(isManned: true, crewNames: ["Jebediah Kerman"]);
        await companion.Client.PostTelemetryAsync(snap);
        await companion.Client.PostEventAsync(new FlightEventRequestDto
        {
            EventType = "StageSeparation",
            TelemetrySnapshot = snap,
            Details = "Short callout: Sí."
        });

        await companion.Client.WaitForNewSubtitlesAsync(0, 1, TimeSpan.FromSeconds(45));
        var wavs = await companion.WaitForWavFilesAsync(1, TimeSpan.FromSeconds(15));
        var report = await SpectralAnalyzer.AnalyzeFileAsync(wavs[0]);

        Assert.True(report.DurationSec >= 0.35);
        Assert.False(double.IsNaN(report.ActiveRmsDbfs));
        Assert.Equal(0, report.ClippedSampleRuns);
    }

    [Fact]
    public async Task T2_F02_LongCompoundUtterance_RespectsMaxClipDurationAndNoClip()
    {
        await using var companion = await CompanionHarness.StartServeAsync();
        var snap = ContractValidator.CreateSampleTelemetry(
            vesselName: "Interplanetary Heavy Cruiser Mark IV",
            bodyName: "Jool",
            altitudeM: 450000,
            speedMps: 4200,
            geeForce: 3.1,
            isManned: true,
            crewNames: ["Jebediah Kerman", "Valentina Kerman"]);

        await companion.Client.PostTelemetryAsync(snap);
        await companion.Client.PostEventAsync(new FlightEventRequestDto
        {
            EventType = "OrbitAchieved",
            TelemetrySnapshot = snap,
            Details = "Full orbital insertion around Jool after long aerocapture and orbital burn sequence"
        });

        await companion.Client.WaitForNewSubtitlesAsync(0, 1, TimeSpan.FromSeconds(45));
        var wavs = await companion.WaitForWavFilesAsync(1, TimeSpan.FromSeconds(20));
        var report = await SpectralAnalyzer.AnalyzeFileAsync(wavs[0]);

        Assert.InRange(report.DurationSec, 0.8, 25.0);
        Assert.True(report.PeakDbfs <= 0.0);
        Assert.Equal(0, report.ClippedSampleRuns);
    }

    [Fact]
    public async Task T2_F02_HighDriveInput_SoftClipperCapsPeaksAtOrBelowZeroDbfs()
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

        var snap = ContractValidator.CreateSampleTelemetry(masterVolume: 1.0f, voiceVolume: 1.0f, geeForce: 8.5);
        await companion.Client.PostTelemetryAsync(snap);
        await companion.Client.PostEventAsync(new FlightEventRequestDto
        {
            EventType = "HardReentry",
            TelemetrySnapshot = snap,
            Details = "Maximum volume high-G reentry call"
        });

        await companion.Client.WaitForNewSubtitlesAsync(0, 1, TimeSpan.FromSeconds(45));
        var wavs = await companion.WaitForWavFilesAsync(1, TimeSpan.FromSeconds(15));
        var report = await SpectralAnalyzer.AnalyzeFileAsync(wavs[0]);

        Assert.True(report.PeakLinear <= 1.0001, $"Peak linear {report.PeakLinear:F4} exceeded 1.0.");
        Assert.True(report.PeakDbfs <= 0.01, $"Peak dBFS {report.PeakDbfs:F2} exceeded 0 dBFS.");
        Assert.Equal(0, report.ClippedSampleRuns);
    }

    [Fact]
    public async Task T2_F02_LeadingTrailingSilenceInSpeech_TrimmedBeforeQuindar()
    {
        await using var companion = await CompanionHarness.StartServeAsync();
        var snap = ContractValidator.CreateSampleTelemetry(isManned: true, crewNames: ["Jebediah Kerman"]);
        await companion.Client.PostTelemetryAsync(snap);
        await companion.Client.PostEventAsync(new FlightEventRequestDto
        {
            EventType = "Launch",
            TelemetrySnapshot = snap,
            Details = "Quindar gap check"
        });

        await companion.Client.WaitForNewSubtitlesAsync(0, 1, TimeSpan.FromSeconds(45));
        var wavs = await companion.WaitForWavFilesAsync(1, TimeSpan.FromSeconds(15));
        var report = await SpectralAnalyzer.AnalyzeFileAsync(wavs[0]);

        Assert.True(report.IntroQuindar.Detected, "Intro Quindar must be detected cleanly.");
        Assert.True(report.IntroQuindar.GapBeforeSpeechMs <= 250.0,
            $"Gap between intro Quindar and trimmed speech was {report.IntroQuindar.GapBeforeSpeechMs:F1} ms (> 250 ms).");
    }

    [Fact]
    public async Task T2_F02_EmptyOrPunctuationOnlyText_DoesNotEmitCorruptWav()
    {
        await using var companion = await CompanionHarness.StartServeAsync();
        var snap = ContractValidator.CreateSampleTelemetry();
        await companion.Client.PostTelemetryAsync(snap);
        await companion.Client.PostEventAsync(new FlightEventRequestDto
        {
            EventType = "IdleChatter",
            TelemetrySnapshot = snap,
            Details = "..."
        });

        await Task.Delay(5000);
        var health = await companion.Client.GetHealthAsync();
        Assert.True(health.Ready);

        foreach (var wav in companion.ListWavFiles())
        {
            var rep = await SpectralAnalyzer.AnalyzeFileAsync(wav);
            Assert.True(rep.DurationSec > 0.1);
            Assert.Equal(0, rep.ClippedSampleRuns);
        }
    }
}
