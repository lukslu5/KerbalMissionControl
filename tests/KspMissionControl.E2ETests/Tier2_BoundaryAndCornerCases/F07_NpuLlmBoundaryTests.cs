using KspMissionControl.E2ETests.Infrastructure;
using Xunit;

namespace KspMissionControl.E2ETests.Tier2_BoundaryAndCornerCases;

[Trait("Tier", "Tier2")]
[Trait("Feature", "F07")]
public sealed class F07_NpuLlmBoundaryTests
{
    [Fact]
    public async Task T2_F07_CorruptBlobInCacheDir_RecoversOrRecompilesOnNpu()
    {
        var modelsDir = TestEnvironment.RequireModelsDir();
        var scratch = TestEnvironment.CreateRunScratchDir("corrupt_blob");
        try
        {
            var cacheDir = Path.Combine(scratch, "cache");
            Directory.CreateDirectory(cacheDir);
            await File.WriteAllBytesAsync(Path.Combine(cacheDir, "corrupt_model.blob"), new byte[] { 0xDE, 0xAD, 0xBE, 0xEF, 0x00 });

            var res = await CompanionHarness.RunCliAsync(
                ["--self-test-npu", "--models-dir", modelsDir, "--cache-dir", cacheDir],
                TimeSpan.FromMinutes(3));

            Assert.Equal(0, res.ExitCode);
            Assert.Contains("NPU", res.Stdout + "\n" + res.Stderr, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            await TestEnvironment.DeleteDirectoryRecursiveAsync(scratch);
        }
    }

    [Fact]
    public async Task T2_F07_ExtremeTelemetryValues_ZeroAndMaxGeeForce_ValidLlmOutput()
    {
        await using var companion = await CompanionHarness.StartServeAsync();
        var extremeSnap = ContractValidator.CreateSampleTelemetry(
            altitudeM: 0.0,
            speedMps: 0.0,
            geeForce: 45.0,
            dynamicPressureKpa: 500.0);

        await companion.Client.PostTelemetryAsync(extremeSnap);
        await companion.Client.PostEventAsync(new FlightEventRequestDto
        {
            EventType = "HardReentry",
            TelemetrySnapshot = extremeSnap,
            Details = "Extreme 45G impact trajectory"
        });

        var items = await companion.Client.WaitForNewSubtitlesAsync(0, 1, TimeSpan.FromSeconds(45));
        Assert.False(string.IsNullOrWhiteSpace(items[0].TextDe));
        Assert.False(string.IsNullOrWhiteSpace(items[0].TextEn));
        Assert.False(string.IsNullOrWhiteSpace(items[0].SpanishText));
    }

    [Fact]
    public async Task T2_F07_EmptyVesselNameAndBodyName_FallsBackToSafeDefaults()
    {
        await using var companion = await CompanionHarness.StartServeAsync();
        var emptyNames = ContractValidator.CreateSampleTelemetry(vesselName: "", bodyName: "", situation: "");
        await companion.Client.PostTelemetryAsync(emptyNames);
        await companion.Client.PostEventAsync(new FlightEventRequestDto
        {
            EventType = "IdleChatter",
            TelemetrySnapshot = emptyNames,
            Details = ""
        });

        var items = await companion.Client.WaitForNewSubtitlesAsync(0, 1, TimeSpan.FromSeconds(45));
        Assert.False(string.IsNullOrWhiteSpace(items[0].TextDisplay));
        Assert.False(string.IsNullOrWhiteSpace(items[0].SpanishText));
    }

    [Fact]
    public async Task T2_F07_BackToBack10InferencePrompts_NoNpuMemoryLeakOrHang()
    {
        await using var companion = await CompanionHarness.StartServeAsync();
        await companion.Client.PostConfigAsync(new CompanionConfigUpdateDto
        {
            Language = "de",
            IdleChatterEnabled = false,
            AmbienceEnabled = false
        });

        long cursor = 0;
        string[] events = ["Launch", "MaxQ", "StageSeparation", "Meco", "OrbitAchieved", "LowFuel", "HardReentry", "PlasmaBlackoutExit", "Landing", "ScienceTransmission"];
        foreach (var evt in events)
        {
            var snap = ContractValidator.CreateSampleTelemetry();
            await companion.Client.PostTelemetryAsync(snap);
            await companion.Client.PostEventAsync(new FlightEventRequestDto { EventType = evt, TelemetrySnapshot = snap, Details = $"Stress {evt}" });
            var items = await companion.Client.WaitForNewSubtitlesAsync(cursor, 1, TimeSpan.FromSeconds(45));
            cursor = items[^1].Id;
            await Task.Delay(3100);
        }

        var health = await companion.Client.GetHealthAsync();
        Assert.True(health.Ready);
        Assert.Equal("NPU", health.LlmDevice, ignoreCase: true);
        Assert.True(health.TotalTransmissions >= 10);
    }

    [Fact]
    public async Task T2_F07_OutputLineLengthBounded_FitsZThemeSubtitleBar()
    {
        await using var companion = await CompanionHarness.StartServeAsync();
        var snap = ContractValidator.CreateSampleTelemetry();
        await companion.Client.PostTelemetryAsync(snap);
        await companion.Client.PostEventAsync(new FlightEventRequestDto
        {
            EventType = "Launch",
            TelemetrySnapshot = snap,
            Details = "Verify concise subtitle bar line lengths"
        });

        var items = await companion.Client.WaitForNewSubtitlesAsync(0, 1, TimeSpan.FromSeconds(45));
        var sub = items[0];
        Assert.InRange(sub.TextDe.Length, 4, 240);
        Assert.InRange(sub.TextEn.Length, 4, 240);
        Assert.InRange(sub.SpanishText.Length, 4, 240);
    }
}
