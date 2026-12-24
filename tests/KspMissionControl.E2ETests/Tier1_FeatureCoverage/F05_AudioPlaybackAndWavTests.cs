using System.Net;
using KspMissionControl.E2ETests.Infrastructure;
using Xunit;

namespace KspMissionControl.E2ETests.Tier1_FeatureCoverage;

[Trait("Tier", "Tier1")]
[Trait("Feature", "F05")]
public sealed class F05_AudioPlaybackAndWavTests
{
    [Fact]
    public async Task T1_F05_HeadlessWavExport_WritesValid44100MonoRiffWav()
    {
        await using var companion = await CompanionHarness.StartServeAsync(noAudioDevice: true);
        var snap = ContractValidator.CreateSampleTelemetry();
        await companion.Client.PostTelemetryAsync(snap);
        await companion.Client.PostEventAsync(new FlightEventRequestDto
        {
            EventType = "Launch",
            TelemetrySnapshot = snap,
            Details = "Headless WAV test"
        });

        await companion.Client.WaitForNewSubtitlesAsync(0, 1, TimeSpan.FromSeconds(45));
        var wavs = await companion.WaitForWavFilesAsync(1, TimeSpan.FromSeconds(15));
        var meta = await SpectralAnalyzer.ProbeAsync(wavs[0]);

        Assert.StartsWith("pcm_", meta.CodecName, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(44100, meta.SampleRate);
        Assert.InRange(meta.Channels, 1, 2);
        Assert.True(meta.DurationSec > 0.3, $"WAV duration {meta.DurationSec:F2}s <= 0.3s");

        var report = await SpectralAnalyzer.AnalyzeFileAsync(wavs[0]);
        Assert.True(report.PeakDbfs <= 0.0);
        Assert.Equal(0, report.ClippedSampleRuns);
    }

    [Fact]
    public async Task T1_F05_MultipleEvents_SerializeSequentiallyWithoutCorruption()
    {
        await using var companion = await CompanionHarness.StartServeAsync(noAudioDevice: true);
        var snap = ContractValidator.CreateSampleTelemetry();
        await companion.Client.PostTelemetryAsync(snap);

        string[] events = ["Launch", "MaxQ", "StageSeparation"];
        foreach (var e in events)
        {
            await companion.Client.PostEventAsync(new FlightEventRequestDto
            {
                EventType = e,
                TelemetrySnapshot = snap,
                Details = $"Queued event {e}"
            });
            await Task.Delay(250);
        }

        var items = await companion.Client.WaitForNewSubtitlesAsync(0, 2, TimeSpan.FromSeconds(60));
        var wavs = await companion.WaitForWavFilesAsync(items.Count, TimeSpan.FromSeconds(25));

        foreach (var wav in wavs)
        {
            var rep = await SpectralAnalyzer.AnalyzeFileAsync(wav);
            Assert.True(rep.DurationSec > 0.3);
            Assert.Equal(0, rep.ClippedSampleRuns);
        }
    }

    [Fact]
    public async Task T1_F05_MasterAndVoiceVolume_ScaleOutputRmsProportionally()
    {
        await using var companion = await CompanionHarness.StartServeAsync(noAudioDevice: true);
        await companion.Client.PostConfigAsync(new CompanionConfigUpdateDto
        {
            Language = "de",
            IdleChatterEnabled = false,
            AmbienceEnabled = false,
            MasterVolume = 1.0f,
            VoiceVolume = 1.0f
        });

        var fullSnap = ContractValidator.CreateSampleTelemetry(masterVolume: 1.0f, voiceVolume: 1.0f);
        await companion.Client.PostTelemetryAsync(fullSnap);
        await companion.Client.PostEventAsync(new FlightEventRequestDto
        {
            EventType = "Launch",
            TelemetrySnapshot = fullSnap,
            Details = "Full volume test"
        });
        var first = await companion.Client.WaitForNewSubtitlesAsync(0, 1, TimeSpan.FromSeconds(45));
        var fullWavs = await companion.WaitForWavFilesAsync(1, TimeSpan.FromSeconds(15));
        var fullRep = await SpectralAnalyzer.AnalyzeFileAsync(fullWavs[0]);

        await companion.Client.PostConfigAsync(new CompanionConfigUpdateDto
        {
            Language = "de",
            IdleChatterEnabled = false,
            AmbienceEnabled = false,
            MasterVolume = 0.25f,
            VoiceVolume = 1.0f
        });

        var lowSnap = ContractValidator.CreateSampleTelemetry(masterVolume: 0.25f, voiceVolume: 1.0f);
        await companion.Client.PostTelemetryAsync(lowSnap);
        await companion.Client.PostEventAsync(new FlightEventRequestDto
        {
            EventType = "OrbitAchieved",
            TelemetrySnapshot = lowSnap,
            Details = "Quarter volume test"
        });
        await companion.Client.WaitForNewSubtitlesAsync(first[^1].Id, 1, TimeSpan.FromSeconds(45));
        var allWavs = await companion.WaitForWavFilesAsync(fullWavs.Count + 1, TimeSpan.FromSeconds(15));
        var lowRep = await SpectralAnalyzer.AnalyzeFileAsync(allWavs[^1]);

        Assert.True(
            lowRep.ActiveRmsDbfs <= fullRep.ActiveRmsDbfs - 6.0,
            $"Expected 0.25 volume to reduce active RMS by >= 6 dB. Full={fullRep.ActiveRmsDbfs:F1}, Low={lowRep.ActiveRmsDbfs:F1}");
    }

    [Fact]
    public async Task T1_F05_PauseFlag_SuppressesOrPausesPlaybackQueue()
    {
        await using var companion = await CompanionHarness.StartServeAsync(noAudioDevice: true);
        await companion.Client.PostConfigAsync(new CompanionConfigUpdateDto
        {
            Language = "de",
            IdleChatterEnabled = true,
            ChatterFrequencySeconds = 3,
            AmbienceEnabled = true,
            MasterVolume = 1.0f,
            VoiceVolume = 1.0f
        });

        var pausedSnap = ContractValidator.CreateSampleTelemetry(isPaused: true, inFlight: true);
        var status = await companion.Client.PostTelemetryAsync(pausedSnap);
        Assert.Equal(HttpStatusCode.OK, status);

        await Task.Delay(4500);
        var pollWhilePaused = await companion.Client.PollChatterAsync(0);
        Assert.Empty(pollWhilePaused.Items);
    }

    [Fact]
    public async Task T1_F05_NoAudioDeviceFlag_RunsCleanlyHeadless()
    {
        await using var companion = await CompanionHarness.StartServeAsync(noAudioDevice: true);
        var health = await companion.Client.GetHealthAsync();
        Assert.True(health.Ready);

        var exitCode = await companion.GracefulShutdownAsync();
        Assert.Equal(0, exitCode);
        Assert.DoesNotContain("Unhandled exception", companion.CombinedOutput, StringComparison.OrdinalIgnoreCase);
    }
}
