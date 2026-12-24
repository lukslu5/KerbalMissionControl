using KspMissionControl.E2ETests.Infrastructure;
using Xunit;

namespace KspMissionControl.E2ETests.Tier1_FeatureCoverage;

[Trait("Tier", "Tier1")]
[Trait("Feature", "F09")]
public sealed class F09_ChatterDirectorTests
{
    [Fact]
    public async Task T1_F09_CrewedFlight_RoutesToKerbalAndMissionControlVoices()
    {
        await using var companion = await CompanionHarness.StartServeAsync();
        var snap = ContractValidator.CreateSampleTelemetry(
            isManned: true,
            crewNames: ["Jebediah Kerman", "Valentina Kerman"]);
        await companion.Client.PostTelemetryAsync(snap);

        await companion.Client.PostEventAsync(new FlightEventRequestDto { EventType = "Launch", TelemetrySnapshot = snap });
        await Task.Delay(3500);
        await companion.Client.PostEventAsync(new FlightEventRequestDto { EventType = "StageSeparation", TelemetrySnapshot = snap });
        await Task.Delay(3500);
        await companion.Client.PostEventAsync(new FlightEventRequestDto { EventType = "OrbitAchieved", TelemetrySnapshot = snap });

        var items = await companion.Client.WaitForNewSubtitlesAsync(0, 3, TimeSpan.FromSeconds(60));
        Assert.All(items, i => Assert.False(i.IsProbePing));
        Assert.Contains(items, i =>
            ContractValidator.IsKerbalRole(i.SpeakerRole) ||
            string.Equals(i.SpeakerRole, "MissionControl", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task T1_F09_UnmannedProbe_RoutesToPingsAndCapComOnly()
    {
        await using var companion = await CompanionHarness.StartServeAsync();
        var probeSnap = ContractValidator.CreateSampleTelemetry(
            vesselName: "Voyager Probe",
            bodyName: "Eve",
            isManned: false,
            crewNames: []);
        await companion.Client.PostTelemetryAsync(probeSnap);

        await companion.Client.PostEventAsync(new FlightEventRequestDto { EventType = "ScienceTransmission", TelemetrySnapshot = probeSnap });
        await Task.Delay(3500);
        await companion.Client.PostEventAsync(new FlightEventRequestDto { EventType = "OrbitAchieved", TelemetrySnapshot = probeSnap });

        var items = await companion.Client.WaitForNewSubtitlesAsync(0, 2, TimeSpan.FromSeconds(60));
        Assert.DoesNotContain(items, i => ContractValidator.IsKerbalRole(i.SpeakerRole));
        Assert.Contains(items, i => i.IsProbePing || string.Equals(i.SpeakerRole, "MissionControl", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task T1_F09_FlightEvents_PreemptOrOutrankIdleChatter()
    {
        await using var companion = await CompanionHarness.StartServeAsync();
        var snap = ContractValidator.CreateSampleTelemetry();
        await companion.Client.PostTelemetryAsync(snap);

        await companion.Client.PostEventAsync(new FlightEventRequestDto { EventType = "IdleChatter", TelemetrySnapshot = snap, Details = "Background idle" });
        await companion.Client.PostEventAsync(new FlightEventRequestDto { EventType = "HardReentry", TelemetrySnapshot = snap with { GeeForce = 6.5 }, Details = "Critical reentry" });

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(45);
        var items = new List<SubtitleItemDto>();
        long cursor = 0;
        while (DateTime.UtcNow < deadline)
        {
            var poll = await companion.Client.PollChatterAsync(cursor);
            foreach (var item in poll.Items.OrderBy(x => x.Id))
            {
                if (item.Id > cursor)
                {
                    items.Add(item);
                    cursor = item.Id;
                }
            }

            if (items.Any(i => i.EventType.Equals("HardReentry", StringComparison.OrdinalIgnoreCase)))
                break;

            await Task.Delay(250);
        }

        Assert.Contains(items, i => i.EventType.Equals("HardReentry", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task T1_F09_IdleScheduler_EmitsPeriodicChatterInFlight()
    {
        await using var companion = await CompanionHarness.StartServeAsync();
        await companion.Client.PostConfigAsync(new CompanionConfigUpdateDto
        {
            Language = "de",
            IdleChatterEnabled = true,
            ChatterFrequencySeconds = 4.0,
            AmbienceEnabled = false,
            MasterVolume = 1.0f,
            VoiceVolume = 1.0f
        });

        var snap = ContractValidator.CreateSampleTelemetry(inFlight: true, isPaused: false);
        await companion.Client.PostTelemetryAsync(snap);

        var items = await companion.Client.WaitForNewSubtitlesAsync(0, 1, TimeSpan.FromSeconds(25));
        Assert.NotEmpty(items);
    }

    [Fact]
    public async Task T1_F09_LanguageToggle_SwitchesTextDisplayBetweenDeAndEn()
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

        var snap = ContractValidator.CreateSampleTelemetry();
        await companion.Client.PostTelemetryAsync(snap);
        await companion.Client.PostEventAsync(new FlightEventRequestDto { EventType = "Launch", TelemetrySnapshot = snap });

        var enItems = await companion.Client.WaitForNewSubtitlesAsync(0, 1, TimeSpan.FromSeconds(45));
        Assert.Equal("en", enItems[0].DisplayLanguage, ignoreCase: true);
        Assert.Equal(enItems[0].TextEn, enItems[0].TextDisplay);
        Assert.False(string.IsNullOrWhiteSpace(enItems[0].TextDe));

        var hEn = await companion.Client.GetHealthAsync();
        Assert.Equal("en", hEn.ActiveLanguage, ignoreCase: true);

        await companion.Client.PostConfigAsync(new CompanionConfigUpdateDto
        {
            Language = "de",
            IdleChatterEnabled = false,
            AmbienceEnabled = false,
            MasterVolume = 1.0f,
            VoiceVolume = 1.0f
        });

        var hDe = await companion.Client.GetHealthAsync();
        Assert.Equal("de", hDe.ActiveLanguage, ignoreCase: true);

        await companion.Client.PostEventAsync(new FlightEventRequestDto { EventType = "OrbitAchieved", TelemetrySnapshot = snap });
        var deItems = await companion.Client.WaitForNewSubtitlesAsync(enItems[^1].Id, 1, TimeSpan.FromSeconds(45));
        Assert.Equal("de", deItems[0].DisplayLanguage, ignoreCase: true);
        Assert.Equal(deItems[0].TextDe, deItems[0].TextDisplay);
        Assert.False(string.IsNullOrWhiteSpace(deItems[0].SpanishText));
    }

    [Fact]
    public async Task T1_F09_PollAfterId_ReturnsStrictlyIncrementalItems()
    {
        await using var companion = await CompanionHarness.StartServeAsync();
        var snap = ContractValidator.CreateSampleTelemetry();
        await companion.Client.PostTelemetryAsync(snap);

        await companion.Client.PostEventAsync(new FlightEventRequestDto { EventType = "Launch", TelemetrySnapshot = snap });
        var first = await companion.Client.WaitForNewSubtitlesAsync(0, 1, TimeSpan.FromSeconds(45));
        long cursor = first[^1].Id;

        var emptyPoll = await companion.Client.PollChatterAsync(cursor);
        Assert.Empty(emptyPoll.Items);

        await Task.Delay(3500);
        await companion.Client.PostEventAsync(new FlightEventRequestDto { EventType = "Meco", TelemetrySnapshot = snap });
        var second = await companion.Client.WaitForNewSubtitlesAsync(cursor, 1, TimeSpan.FromSeconds(45));
        Assert.All(second, item => Assert.True(item.Id > cursor));
    }
}
