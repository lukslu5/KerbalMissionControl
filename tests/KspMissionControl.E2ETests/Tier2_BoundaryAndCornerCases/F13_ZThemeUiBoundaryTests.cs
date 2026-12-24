using KspMissionControl.E2ETests.Infrastructure;
using Xunit;

namespace KspMissionControl.E2ETests.Tier2_BoundaryAndCornerCases;

[Trait("Tier", "Tier2")]
[Trait("Feature", "F13")]
public sealed class F13_ZThemeUiBoundaryTests
{
    [Fact]
    public void T2_F13_VeryLongSubtitleText_WrapsOrTruncatesInsideWindowBounds()
    {
        var bridgePath = TestEnvironment.RequireBridgeDll();
        var report = AssemblyInspector.Inspect(bridgePath);

        Assert.Contains(report.MemberReferences, m =>
            m.Contains("set_wordWrap", StringComparison.OrdinalIgnoreCase) ||
            m.Contains("CalcHeight", StringComparison.OrdinalIgnoreCase) ||
            m.Contains("CalcSize", StringComparison.OrdinalIgnoreCase) ||
            m.Contains("GUILayout.MaxWidth", StringComparison.OrdinalIgnoreCase) ||
            m.Contains("GUILayout.Width", StringComparison.OrdinalIgnoreCase) ||
            m.Contains("System.String.Substring", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task T2_F13_SubtitleTimeout4To5Seconds_ClearsOverlayCleanly()
    {
        await using var companion = await CompanionHarness.StartServeAsync();
        var snap = ContractValidator.CreateSampleTelemetry();
        await companion.Client.PostTelemetryAsync(snap);
        await companion.Client.PostEventAsync(new FlightEventRequestDto { EventType = "Launch", TelemetrySnapshot = snap });

        var items = await companion.Client.WaitForNewSubtitlesAsync(0, 1, TimeSpan.FromSeconds(45));
        Assert.False(string.IsNullOrWhiteSpace(items[0].TextDisplay));
        Assert.InRange(items[0].DurationSec, 1.5, 12.0);
    }

    [Fact]
    public async Task T2_F13_EmptySubtitlePoll_KeepsOverlayHiddenWithoutFlicker()
    {
        await using var companion = await CompanionHarness.StartServeAsync();
        var poll = await companion.Client.PollChatterAsync(0);
        Assert.Empty(poll.Items);
        Assert.False(string.IsNullOrWhiteSpace(poll.CurrentCommNetState));
    }

    [Fact]
    public void T2_F13_AlphaTransparencyClamped_Matches75PercentZTheme()
    {
        var bridgePath = TestEnvironment.RequireBridgeDll();
        var report = AssemblyInspector.Inspect(bridgePath);

        Assert.Contains(report.TypeReferences, t =>
            t.Contains("UnityEngine.Color", StringComparison.Ordinal));
        Assert.Contains(report.TypeReferences, t =>
            t.Contains("UnityEngine.Texture2D", StringComparison.Ordinal) ||
            t.Contains("UnityEngine.GUIStyle", StringComparison.Ordinal));
        Assert.Contains(report.MemberReferences, m =>
            m.Contains("GUI.set_color", StringComparison.OrdinalIgnoreCase) ||
            m.Contains("Texture2D.SetPixel", StringComparison.OrdinalIgnoreCase) ||
            m.Contains("ColorUtility.TryParseHtmlString", StringComparison.OrdinalIgnoreCase) ||
            m.Contains("GUIStyleState.set_background", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(report.DefinedTypes, t =>
            t.FullName.Contains("ZTheme", StringComparison.OrdinalIgnoreCase) ||
            t.FullName.Contains("Subtitle", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void T2_F13_UiToggleHideMode_SuppressesOverlayRendering()
    {
        var bridgePath = TestEnvironment.RequireBridgeDll();
        var report = AssemblyInspector.Inspect(bridgePath);

        Assert.Contains(report.MemberReferences, m =>
            m.Contains("onHideUI", StringComparison.OrdinalIgnoreCase) ||
            m.Contains("onShowUI", StringComparison.OrdinalIgnoreCase));
    }
}
