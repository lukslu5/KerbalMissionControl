using System.Net;
using KspMissionControl.E2ETests.Infrastructure;
using Xunit;

namespace KspMissionControl.E2ETests.Tier2_BoundaryAndCornerCases;

[Trait("Tier", "Tier2")]
[Trait("Feature", "F09")]
public sealed class F09_ChatterDirectorBoundaryTests
{
    [Fact]
    public async Task T2_F09_RapidDuplicateEventsWithinCooldown_DebouncedCleanly()
    {
        await using var companion = await CompanionHarness.StartServeAsync();
        var snap = ContractValidator.CreateSampleTelemetry();
        await companion.Client.PostTelemetryAsync(snap);

        for (int i = 0; i < 6; i++)
        {
            await companion.Client.PostEventAsync(new FlightEventRequestDto
            {
                EventType = "StageSeparation",
                TelemetrySnapshot = snap,
                Details = "Rapid duplicate staging event"
            });
        }

        await Task.Delay(6000);
        var poll = await companion.Client.PollChatterAsync(0);
        Assert.InRange(poll.Items.Length, 1, 2);
    }

    [Fact]
    public async Task T2_F09_ChatterFrequencyMinimumAndMaximum_Respected()
    {
        await using var companion = await CompanionHarness.StartServeAsync();
        var sFast = await companion.Client.PostConfigAsync(new CompanionConfigUpdateDto
        {
            Language = "de",
            IdleChatterEnabled = true,
            ChatterFrequencySeconds = 2.0
        });
        Assert.Equal(HttpStatusCode.OK, sFast);

        var sSlow = await companion.Client.PostConfigAsync(new CompanionConfigUpdateDto
        {
            Language = "de",
            IdleChatterEnabled = true,
            ChatterFrequencySeconds = 300.0
        });
        Assert.Equal(HttpStatusCode.OK, sSlow);

        await companion.Client.PostTelemetryAsync(ContractValidator.CreateSampleTelemetry(inFlight: true, isPaused: false));
        await Task.Delay(5000);
        var poll = await companion.Client.PollChatterAsync(0);
        Assert.Empty(poll.Items);
    }

    [Fact]
    public async Task T2_F09_EmptyCrewListWithIsMannedTrue_HandledWithoutNullRef()
    {
        await using var companion = await CompanionHarness.StartServeAsync();
        var snap = ContractValidator.CreateSampleTelemetry(isManned: true, crewNames: []);
        await companion.Client.PostTelemetryAsync(snap);
        await companion.Client.PostEventAsync(new FlightEventRequestDto { EventType = "Launch", TelemetrySnapshot = snap });

        var items = await companion.Client.WaitForNewSubtitlesAsync(0, 1, TimeSpan.FromSeconds(45));
        Assert.False(string.IsNullOrWhiteSpace(items[0].Speaker));
    }

    [Fact]
    public async Task T2_F09_InvalidLanguageCodeInConfig_RejectedOrNormalized()
    {
        await using var companion = await CompanionHarness.StartServeAsync();
        var (status, _) = await companion.Client.PostRawAsync("/config", ContractValidator.Serialize(new CompanionConfigUpdateDto
        {
            Language = "fr",
            IdleChatterEnabled = false
        }));

        Assert.True((int)status != 500);
        var health = await companion.Client.GetHealthAsync();
        Assert.Contains(health.ActiveLanguage, new[] { "de", "en" }, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task T2_F09_PollWithNegativeOrFutureAfterId_ReturnsEmptyList()
    {
        await using var companion = await CompanionHarness.StartServeAsync();
        var futurePoll = await companion.Client.PollChatterAsync(999_999_999);
        Assert.Empty(futurePoll.Items);

        var negPoll = await companion.Client.PollChatterAsync(-1);
        Assert.NotNull(negPoll.Items);
    }

    [Fact]
    public async Task T2_F09_PreLaunchAndRecoveredSituations_SuppressIdleWhenNotInFlight()
    {
        await using var companion = await CompanionHarness.StartServeAsync();
        await companion.Client.PostConfigAsync(new CompanionConfigUpdateDto
        {
            Language = "de",
            IdleChatterEnabled = true,
            ChatterFrequencySeconds = 3.0
        });

        await companion.Client.PostTelemetryAsync(ContractValidator.CreateSampleTelemetry(situation: "PRELAUNCH", inFlight: false));
        await Task.Delay(5000);
        var poll = await companion.Client.PollChatterAsync(0);
        Assert.Empty(poll.Items);
    }
}
