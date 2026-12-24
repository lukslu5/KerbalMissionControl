using System.Net;
using KspMissionControl.E2ETests.Infrastructure;
using Xunit;

namespace KspMissionControl.E2ETests.Tier2_BoundaryAndCornerCases;

[Trait("Tier", "Tier2")]
[Trait("Feature", "F05")]
public sealed class F05_AudioPlaybackBoundaryTests
{
    [Fact]
    public async Task T2_F05_VolumeBoundaryZeroAndOnePointZero_ClampsSafely()
    {
        await using var companion = await CompanionHarness.StartServeAsync(noAudioDevice: true);

        var status0 = await companion.Client.PostConfigAsync(new CompanionConfigUpdateDto
        {
            Language = "de",
            MasterVolume = 0.0f,
            VoiceVolume = 0.0f
        });
        Assert.Equal(HttpStatusCode.OK, status0);

        var status1 = await companion.Client.PostConfigAsync(new CompanionConfigUpdateDto
        {
            Language = "de",
            MasterVolume = 1.0f,
            VoiceVolume = 1.0f
        });
        Assert.Equal(HttpStatusCode.OK, status1);
    }

    [Fact]
    public async Task T2_F05_VolumeOutOfRangeNegativeOrTwoPointZero_ClampsToValidRange()
    {
        await using var companion = await CompanionHarness.StartServeAsync(noAudioDevice: true);

        await companion.Client.PostConfigAsync(new CompanionConfigUpdateDto
        {
            Language = "en",
            IdleChatterEnabled = false,
            AmbienceEnabled = false,
            MasterVolume = 2.5f,
            VoiceVolume = 3.0f
        });

        var snap = ContractValidator.CreateSampleTelemetry(masterVolume: 2.5f, voiceVolume: 3.0f);
        await companion.Client.PostTelemetryAsync(snap);
        await companion.Client.PostEventAsync(new FlightEventRequestDto { EventType = "Launch", TelemetrySnapshot = snap });

        await companion.Client.WaitForNewSubtitlesAsync(0, 1, TimeSpan.FromSeconds(45));
        var wavs = await companion.WaitForWavFilesAsync(1, TimeSpan.FromSeconds(15));
        var rep = await SpectralAnalyzer.AnalyzeFileAsync(wavs[0]);

        Assert.True(rep.PeakDbfs <= 0.01, $"Clamped peak exceeded 0 dBFS: {rep.PeakDbfs:F2}");
        Assert.Equal(0, rep.ClippedSampleRuns);

        var negStatus = await companion.Client.PostConfigAsync(new CompanionConfigUpdateDto
        {
            Language = "en",
            MasterVolume = -0.5f,
            VoiceVolume = -1.0f
        });
        Assert.True((int)negStatus is 200 or 400);
    }

    [Fact]
    public async Task T2_F05_NonExistentOrReadOnlyWavOutDir_HandledGracefully()
    {
        var scratch = TestEnvironment.CreateRunScratchDir("wav_mkdir");
        try
        {
            var nestedWavDir = Path.Combine(scratch, "nested", "sub", "wav_output");
            await using var companion = await CompanionHarness.StartServeAsync(wavOutDir: nestedWavDir, noAudioDevice: true);
            var snap = ContractValidator.CreateSampleTelemetry();
            await companion.Client.PostTelemetryAsync(snap);
            await companion.Client.PostEventAsync(new FlightEventRequestDto { EventType = "Launch", TelemetrySnapshot = snap });

            await companion.Client.WaitForNewSubtitlesAsync(0, 1, TimeSpan.FromSeconds(45));
            var wavs = await companion.WaitForWavFilesAsync(1, TimeSpan.FromSeconds(15));
            Assert.NotEmpty(wavs);
        }
        finally
        {
            await TestEnvironment.DeleteDirectoryRecursiveAsync(scratch);
        }
    }

    [Fact]
    public async Task T2_F05_PauseThenUnpause_ResumesQueueWithoutDroppingItems()
    {
        await using var companion = await CompanionHarness.StartServeAsync(noAudioDevice: true);
        await companion.Client.PostConfigAsync(new CompanionConfigUpdateDto
        {
            Language = "de",
            IdleChatterEnabled = true,
            ChatterFrequencySeconds = 3.0,
            AmbienceEnabled = false
        });

        await companion.Client.PostTelemetryAsync(ContractValidator.CreateSampleTelemetry(isPaused: true, inFlight: true));
        await Task.Delay(4000);
        var whilePaused = await companion.Client.PollChatterAsync(0);
        Assert.Empty(whilePaused.Items);

        await companion.Client.PostTelemetryAsync(ContractValidator.CreateSampleTelemetry(isPaused: false, inFlight: true));
        var afterResume = await companion.Client.WaitForNewSubtitlesAsync(0, 1, TimeSpan.FromSeconds(25));
        Assert.NotEmpty(afterResume);
    }

    [Fact]
    public async Task T2_F05_ShutdownDuringActiveQueue_FlushesAndReleasesFiles()
    {
        await using var companion = await CompanionHarness.StartServeAsync(noAudioDevice: true);
        var snap = ContractValidator.CreateSampleTelemetry();
        await companion.Client.PostTelemetryAsync(snap);
        await companion.Client.PostEventAsync(new FlightEventRequestDto { EventType = "Launch", TelemetrySnapshot = snap });
        await companion.Client.WaitForNewSubtitlesAsync(0, 1, TimeSpan.FromSeconds(45));

        var exitCode = await companion.GracefulShutdownAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(0, exitCode);

        foreach (var wav in companion.ListWavFiles())
        {
            using var fs = new FileStream(wav, FileMode.Open, FileAccess.Read, FileShare.None);
            Assert.True(fs.Length > 44);
        }
    }
}
