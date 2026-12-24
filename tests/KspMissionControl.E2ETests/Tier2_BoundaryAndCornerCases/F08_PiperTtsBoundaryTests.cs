using KspMissionControl.E2ETests.Infrastructure;
using Xunit;

namespace KspMissionControl.E2ETests.Tier2_BoundaryAndCornerCases;

[Trait("Tier", "Tier2")]
[Trait("Feature", "F08")]
public sealed class F08_PiperTtsBoundaryTests
{
    [Fact]
    public async Task T2_F08_UnknownKerbalCrewName_MapsDeterministicallyToValidVoice()
    {
        await using var companion = await CompanionHarness.StartServeAsync();
        var snap = ContractValidator.CreateSampleTelemetry(
            isManned: true,
            crewNames: ["Bill Kerman", "Custom Astronaut Kerman"]);
        await companion.Client.PostTelemetryAsync(snap);
        await companion.Client.PostEventAsync(new FlightEventRequestDto
        {
            EventType = "Eva",
            TelemetrySnapshot = snap,
            Details = "Unknown crew voice mapping"
        });

        var items = await companion.Client.WaitForNewSubtitlesAsync(0, 1, TimeSpan.FromSeconds(45));
        Assert.False(string.IsNullOrWhiteSpace(items[0].Speaker));
        var wavs = await companion.WaitForWavFilesAsync(1, TimeSpan.FromSeconds(15));
        var rep = await SpectralAnalyzer.AnalyzeFileAsync(wavs[0]);
        Assert.True(rep.DurationSec > 0.5);
        Assert.Equal(0, rep.ClippedSampleRuns);
    }

    [Fact]
    public async Task T2_F08_SpanishNumbersAndUnits_PronouncedWithoutCrash()
    {
        await using var companion = await CompanionHarness.StartServeAsync();
        var snap = ContractValidator.CreateSampleTelemetry(
            altitudeM: 12500.75,
            speedMps: 1432.5,
            geeForce: 3.4);
        await companion.Client.PostTelemetryAsync(snap);
        await companion.Client.PostEventAsync(new FlightEventRequestDto
        {
            EventType = "MaxQ",
            TelemetrySnapshot = snap,
            Details = "12.500 m, 3,4 G, 1.432 m/s"
        });

        var items = await companion.Client.WaitForNewSubtitlesAsync(0, 1, TimeSpan.FromSeconds(45));
        Assert.False(string.IsNullOrWhiteSpace(items[0].SpanishText));
        var wavs = await companion.WaitForWavFilesAsync(1, TimeSpan.FromSeconds(15));
        var rep = await SpectralAnalyzer.AnalyzeFileAsync(wavs[0]);
        Assert.True(rep.DurationSec > 0.4);
    }

    [Fact]
    public async Task T2_F08_MultiWordSpanishSentenceWithQuestionMarks_ValidWav()
    {
        await using var companion = await CompanionHarness.StartServeAsync();
        var snap = ContractValidator.CreateSampleTelemetry(isManned: true, crewNames: ["Valentina Kerman"]);
        await companion.Client.PostTelemetryAsync(snap);
        await companion.Client.PostEventAsync(new FlightEventRequestDto
        {
            EventType = "LowFuel",
            TelemetrySnapshot = snap,
            Details = "¡Atención! ¿Confirmamos reserva de combustible?"
        });

        await companion.Client.WaitForNewSubtitlesAsync(0, 1, TimeSpan.FromSeconds(45));
        var wavs = await companion.WaitForWavFilesAsync(1, TimeSpan.FromSeconds(15));
        var rep = await SpectralAnalyzer.AnalyzeFileAsync(wavs[0]);
        Assert.True(rep.BandEnergy300To3000 >= 0.75);
        Assert.Equal(0, rep.ClippedSampleRuns);
    }

    [Fact]
    public async Task T2_F08_FallbackDiagnosticReason_NeverNullOrGenericWhenOnCpu()
    {
        await using var companion = await CompanionHarness.StartServeAsync();
        var health = await companion.Client.GetHealthAsync();

        if (string.Equals(health.TtsDevice, "CPU", StringComparison.OrdinalIgnoreCase))
        {
            Assert.False(string.IsNullOrWhiteSpace(health.TtsFallbackReason));
            Assert.True(health.TtsFallbackReason!.Length >= 10,
                $"TtsFallbackReason '{health.TtsFallbackReason}' is too generic.");
        }
        else
        {
            Assert.Equal("NPU", health.TtsDevice, ignoreCase: true);
        }
    }

    [Fact]
    public async Task T2_F08_ConcurrentEventRequests_DoNotRaceSherpaOnnxSession()
    {
        await using var companion = await CompanionHarness.StartServeAsync();
        var snap = ContractValidator.CreateSampleTelemetry();
        await companion.Client.PostTelemetryAsync(snap);

        var tasks = new[]
        {
            companion.Client.PostEventAsync(new FlightEventRequestDto { EventType = "Launch", TelemetrySnapshot = snap }),
            companion.Client.PostEventAsync(new FlightEventRequestDto { EventType = "MaxQ", TelemetrySnapshot = snap }),
            companion.Client.PostEventAsync(new FlightEventRequestDto { EventType = "StageSeparation", TelemetrySnapshot = snap }),
            companion.Client.PostEventAsync(new FlightEventRequestDto { EventType = "Meco", TelemetrySnapshot = snap })
        };
        await Task.WhenAll(tasks);

        var items = await companion.Client.WaitForNewSubtitlesAsync(0, 1, TimeSpan.FromSeconds(45));
        Assert.NotEmpty(items);
        var health = await companion.Client.GetHealthAsync();
        Assert.True(health.Ready);
    }
}
