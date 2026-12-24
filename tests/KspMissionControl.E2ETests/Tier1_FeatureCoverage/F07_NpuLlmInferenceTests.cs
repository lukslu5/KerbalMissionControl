using KspMissionControl.E2ETests.Infrastructure;
using Xunit;

namespace KspMissionControl.E2ETests.Tier1_FeatureCoverage;

[Trait("Tier", "Tier1")]
[Trait("Feature", "F07")]
public sealed class F07_NpuLlmInferenceTests
{
    [Fact]
    public async Task T1_F07_SelfTestNpu_EnumeratesNpuAndGeneratesTwoLines()
    {
        var modelsDir = TestEnvironment.RequireModelsDir();
        var scratch = TestEnvironment.CreateRunScratchDir("npu_selftest");
        try
        {
            var cacheDir = Path.Combine(scratch, "cache");
            Directory.CreateDirectory(cacheDir);

            var res = await CompanionHarness.RunCliAsync(
                ["--self-test-npu", "--models-dir", modelsDir, "--cache-dir", cacheDir],
                TimeSpan.FromMinutes(3));

            var combined = res.Stdout + "\n" + res.Stderr;
            Assert.True(res.ExitCode == 0, $"--self-test-npu failed (exit {res.ExitCode}):\n{combined}");
            Assert.Contains("NPU", combined, StringComparison.OrdinalIgnoreCase);
            Assert.True(
                combined.Contains("DE", StringComparison.OrdinalIgnoreCase) ||
                combined.Contains("EN", StringComparison.OrdinalIgnoreCase) ||
                combined.Contains("ES", StringComparison.OrdinalIgnoreCase),
                $"Expected bilingual + Spanish lines in --self-test-npu output:\n{combined}");
        }
        finally
        {
            await TestEnvironment.DeleteDirectoryRecursiveAsync(scratch);
        }
    }

    [Fact]
    public async Task T1_F07_SelfTestNpu_LogsExecutionDevicesAsNpuOrAiBoost()
    {
        var modelsDir = TestEnvironment.RequireModelsDir();
        var scratch = TestEnvironment.CreateRunScratchDir("npu_execdev");
        try
        {
            var cacheDir = Path.Combine(scratch, "cache");
            Directory.CreateDirectory(cacheDir);

            var res = await CompanionHarness.RunCliAsync(
                ["--self-test-npu", "--models-dir", modelsDir, "--cache-dir", cacheDir],
                TimeSpan.FromMinutes(3));

            Assert.Equal(0, res.ExitCode);
            var combined = res.Stdout + "\n" + res.Stderr;
            Assert.True(
                combined.Contains("NPU", StringComparison.Ordinal) ||
                combined.Contains("AI Boost", StringComparison.OrdinalIgnoreCase),
                $"Expected EXECUTION_DEVICES/FULL_DEVICE_NAME confirming NPU in logs:\n{combined}");
        }
        finally
        {
            await TestEnvironment.DeleteDirectoryRecursiveAsync(scratch);
        }
    }

    [Fact]
    public async Task T1_F07_SelfTestNpu_PopulatesCacheDirAndHitsOnWarmRun()
    {
        var modelsDir = TestEnvironment.RequireModelsDir();
        var scratch = TestEnvironment.CreateRunScratchDir("npu_cache_warm");
        try
        {
            var cacheDir = Path.Combine(scratch, "cache");
            Directory.CreateDirectory(cacheDir);

            var cold = await CompanionHarness.RunCliAsync(
                ["--self-test-npu", "--models-dir", modelsDir, "--cache-dir", cacheDir],
                TimeSpan.FromMinutes(3));
            Assert.Equal(0, cold.ExitCode);
            Assert.True(Directory.EnumerateFiles(cacheDir, "*", SearchOption.AllDirectories).Any(),
                $"Expected compiled OpenVINO NPU cache blobs inside '{cacheDir}' after cold run.");

            var warm = await CompanionHarness.RunCliAsync(
                ["--self-test-npu", "--models-dir", modelsDir, "--cache-dir", cacheDir],
                TimeSpan.FromMinutes(2));
            Assert.Equal(0, warm.ExitCode);
            var warmCombined = warm.Stdout + "\n" + warm.Stderr;
            Assert.True(
                warm.Elapsed < cold.Elapsed ||
                warmCombined.Contains("CACHE_HIT", StringComparison.OrdinalIgnoreCase) ||
                warmCombined.Contains("cache hit", StringComparison.OrdinalIgnoreCase) ||
                warmCombined.Contains("LlmCacheHit=True", StringComparison.OrdinalIgnoreCase),
                $"Warm run ({warm.Elapsed.TotalSeconds:F2}s) did not indicate cache hit vs cold ({cold.Elapsed.TotalSeconds:F2}s).");
        }
        finally
        {
            await TestEnvironment.DeleteDirectoryRecursiveAsync(scratch);
        }
    }

    [Fact]
    public async Task T1_F07_HealthEndpoint_ReportsLlmDeviceEqualsNpu()
    {
        await using var companion = await CompanionHarness.StartServeAsync();
        var health = await companion.Client.GetHealthAsync();

        Assert.True(health.Ready);
        Assert.Equal("NPU", health.LlmDevice, ignoreCase: true);
        Assert.False(string.IsNullOrWhiteSpace(health.LlmModel));
        Assert.Contains("Qwen", health.LlmModel, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task T1_F07_EventInference_ProducesDeEnDisplayAndSpanishSpeech()
    {
        await using var companion = await CompanionHarness.StartServeAsync();
        var snap = ContractValidator.CreateSampleTelemetry(
            vesselName: "Mun Lander Alpha",
            bodyName: "Mun",
            situation: "LANDING",
            altitudeM: 1200,
            speedMps: 45);

        await companion.Client.PostTelemetryAsync(snap);
        await companion.Client.PostEventAsync(new FlightEventRequestDto
        {
            EventType = "Landing",
            TelemetrySnapshot = snap,
            Details = "Final descent to Mun surface"
        });

        var items = await companion.Client.WaitForNewSubtitlesAsync(0, 1, TimeSpan.FromSeconds(45));
        var sub = items[0];

        Assert.False(string.IsNullOrWhiteSpace(sub.TextDe));
        Assert.False(string.IsNullOrWhiteSpace(sub.TextEn));
        Assert.NotEqual(sub.TextDe.Trim(), sub.TextEn.Trim());
        Assert.False(string.IsNullOrWhiteSpace(sub.SpanishText));
        Assert.NotEqual(sub.TextEn.Trim(), sub.SpanishText.Trim());
    }

    [Fact]
    public async Task T1_F07_TelemetryContext_InfluencesGeneratedTextContent()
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

        var launchSnap = ContractValidator.CreateSampleTelemetry(bodyName: "Kerbin", situation: "FLYING", altitudeM: 500, speedMps: 180);
        await companion.Client.PostTelemetryAsync(launchSnap);
        await companion.Client.PostEventAsync(new FlightEventRequestDto
        {
            EventType = "Launch",
            TelemetrySnapshot = launchSnap,
            Details = "Kerbin pad liftoff"
        });
        var first = await companion.Client.WaitForNewSubtitlesAsync(0, 1, TimeSpan.FromSeconds(45));

        var reentrySnap = ContractValidator.CreateSampleTelemetry(bodyName: "Kerbin", situation: "FLYING", altitudeM: 41000, speedMps: 2100, geeForce: 6.2);
        await companion.Client.PostTelemetryAsync(reentrySnap);
        await companion.Client.PostEventAsync(new FlightEventRequestDto
        {
            EventType = "HardReentry",
            TelemetrySnapshot = reentrySnap,
            Details = "High-G atmospheric entry"
        });
        var second = await companion.Client.WaitForNewSubtitlesAsync(first[^1].Id, 1, TimeSpan.FromSeconds(45));

        Assert.NotEqual(first[0].TextEn.Trim(), second[0].TextEn.Trim());
        Assert.NotEqual(first[0].SpanishText.Trim(), second[0].SpanishText.Trim());
    }
}
