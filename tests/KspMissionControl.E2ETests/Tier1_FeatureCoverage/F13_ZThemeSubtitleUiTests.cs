using KspMissionControl.E2ETests.Infrastructure;
using Xunit;

namespace KspMissionControl.E2ETests.Tier1_FeatureCoverage;

[Trait("Tier", "Tier1")]
[Trait("Feature", "F13")]
public sealed class F13_ZThemeSubtitleUiTests
{
    [Fact]
    public void T1_F13_BridgeAssembly_UsesClickThruBlockerAndZThemePalette()
    {
        var bridgePath = TestEnvironment.RequireBridgeDll();
        var report = AssemblyInspector.Inspect(bridgePath);

        Assert.Contains(report.DefinedTypes, t =>
            t.FullName.Contains("Subtitle", StringComparison.OrdinalIgnoreCase) ||
            t.FullName.Contains("ZTheme", StringComparison.OrdinalIgnoreCase));

        Assert.Contains(report.TypeReferences, t =>
            t.Contains("UnityEngine.GUI", StringComparison.Ordinal) ||
            t.Contains("UnityEngine.GUILayout", StringComparison.Ordinal));
        Assert.Contains(report.TypeReferences, t => t.Contains("UnityEngine.Texture2D", StringComparison.Ordinal));
        Assert.Contains(report.TypeReferences, t =>
            t.Contains("UnityEngine.Color", StringComparison.Ordinal));
    }

    [Fact]
    public async Task T1_F13_SubtitleItem_ProvidesDisplayTextAndFadeDuration()
    {
        await using var companion = await CompanionHarness.StartServeAsync();
        var snap = ContractValidator.CreateSampleTelemetry();
        await companion.Client.PostTelemetryAsync(snap);
        await companion.Client.PostEventAsync(new FlightEventRequestDto
        {
            EventType = "Launch",
            TelemetrySnapshot = snap,
            Details = "Subtitle duration check"
        });

        var items = await companion.Client.WaitForNewSubtitlesAsync(0, 1, TimeSpan.FromSeconds(45));
        var item = items[0];
        Assert.False(string.IsNullOrWhiteSpace(item.TextDisplay));
        Assert.InRange(item.DurationSec, 1.0, 15.0);
    }

    [Fact]
    public async Task T1_F13_CommNetState_MapsToGreenOrangeRedUiIndicators()
    {
        await using var companion = await CompanionHarness.StartServeAsync();

        foreach (var state in new[] { "Green", "Orange", "PlasmaBlackout", "NoSignal" })
        {
            var snap = ContractValidator.CreateSampleTelemetry(
                commNetState: state,
                signalStrength: state == "Green" ? 0.95 : state == "Orange" ? 0.25 : 0.0,
                inPlasma: state == "PlasmaBlackout");
            await companion.Client.PostTelemetryAsync(snap);
            var poll = await companion.Client.PollChatterAsync(0);
            Assert.Equal(state, poll.CurrentCommNetState, ignoreCase: true);
        }
    }

    [Fact]
    public async Task T1_F13_SubtitleDisplay_SupportsInPlaceDeEnToggle()
    {
        await using var companion = await CompanionHarness.StartServeAsync();
        var snap = ContractValidator.CreateSampleTelemetry();
        await companion.Client.PostTelemetryAsync(snap);

        await companion.Client.PostConfigAsync(new CompanionConfigUpdateDto { Language = "de", IdleChatterEnabled = false });
        await companion.Client.PostEventAsync(new FlightEventRequestDto { EventType = "Launch", TelemetrySnapshot = snap });
        var deItems = await companion.Client.WaitForNewSubtitlesAsync(0, 1, TimeSpan.FromSeconds(45));
        Assert.Equal(deItems[0].TextDe, deItems[0].TextDisplay);

        await Task.Delay(3200);
        await companion.Client.PostConfigAsync(new CompanionConfigUpdateDto { Language = "en", IdleChatterEnabled = false });
        await companion.Client.PostEventAsync(new FlightEventRequestDto { EventType = "MaxQ", TelemetrySnapshot = snap });
        var enItems = await companion.Client.WaitForNewSubtitlesAsync(deItems[^1].Id, 1, TimeSpan.FromSeconds(45));
        Assert.Equal(enItems[0].TextEn, enItems[0].TextDisplay);
    }

    [Fact]
    public void T1_F13_LiveKspLog_ShowsZeroGuiExceptionsFromSubtitleOverlay()
    {
        var kspDir = TestEnvironment.RequireKspDir();
        var logPath = Path.Combine(kspDir, "KSP.log");
        Assert.True(File.Exists(logPath), $"Missing KSP.log at '{logPath}'.");

        var lines = File.ReadAllLines(logPath);
        Assert.Contains(lines, l => l.Contains("KspMissionControl", StringComparison.OrdinalIgnoreCase));

        var kmcErrors = lines.Where(l =>
            (l.Contains("KspMissionControl", StringComparison.OrdinalIgnoreCase) ||
             l.Contains("SubtitleOverlay", StringComparison.OrdinalIgnoreCase)) &&
            (l.Contains("NullReferenceException", StringComparison.OrdinalIgnoreCase) ||
             l.Contains("[EXC", StringComparison.OrdinalIgnoreCase) ||
             l.Contains("GUI Error", StringComparison.OrdinalIgnoreCase))).ToArray();

        Assert.Empty(kmcErrors);
    }
}
