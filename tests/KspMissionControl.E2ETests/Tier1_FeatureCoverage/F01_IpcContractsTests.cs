using System.Net;
using System.Text.Json;
using KspMissionControl.E2ETests.Infrastructure;
using Xunit;

namespace KspMissionControl.E2ETests.Tier1_FeatureCoverage;

[Trait("Tier", "Tier1")]
[Trait("Feature", "F01")]
public sealed class F01_IpcContractsTests
{
    [Fact]
    [Trait("Category", "SelfCheck")]
    public void T1_F01_HealthStatus_RoundTripsAllFields()
    {
        var dto = new HealthStatusDto
        {
            Ready = true,
            LlmDevice = "NPU",
            LlmModel = "Qwen2.5-1.5B-Instruct-int4-ov",
            LlmCacheHit = true,
            TtsDevice = "CPU",
            TtsFallbackReason = "OpenVINO NPU rejected dynamic VITS shape; using SherpaOnnx CPU",
            ActiveLanguage = "de",
            TotalTransmissions = 14
        };

        var json = ContractValidator.Serialize(dto);
        ContractValidator.AssertRequiredJsonProperties(
            json,
            ("ready", [JsonValueKind.True]),
            ("llmDevice", [JsonValueKind.String]),
            ("llmModel", [JsonValueKind.String]),
            ("llmCacheHit", [JsonValueKind.True]),
            ("ttsDevice", [JsonValueKind.String]),
            ("ttsFallbackReason", [JsonValueKind.String]),
            ("activeLanguage", [JsonValueKind.String]),
            ("totalTransmissions", [JsonValueKind.Number]));

        var roundTrip = ContractValidator.DeserializeStrict<HealthStatusDto>(json);
        Assert.Equal(dto, roundTrip);
    }

    [Fact]
    [Trait("Category", "SelfCheck")]
    public void T1_F01_TelemetrySnapshot_SerializesAllCommNetAndSituationFields()
    {
        foreach (var commNet in ContractValidator.CanonicalCommNetStates)
        {
            var snap = ContractValidator.CreateSampleTelemetry(
                vesselName: "Mun Explorer II",
                bodyName: "Mun",
                situation: "ORBITING",
                altitudeM: 42500.5,
                speedMps: 542.3,
                geeForce: 0.45,
                dynamicPressureKpa: 0.0,
                isManned: true,
                crewNames: ["Jebediah Kerman", "Valentina Kerman"],
                commNetState: commNet,
                signalStrength: commNet == "NoSignal" ? 0.0 : 0.72,
                inPlasma: commNet == "PlasmaBlackout",
                masterVolume: 0.85f,
                voiceVolume: 0.90f,
                isPaused: false,
                inFlight: true);

            var json = ContractValidator.Serialize(snap);
            ContractValidator.AssertRequiredJsonProperties(
                json,
                ("vesselName", [JsonValueKind.String]),
                ("bodyName", [JsonValueKind.String]),
                ("situation", [JsonValueKind.String]),
                ("altitudeM", [JsonValueKind.Number]),
                ("speedMps", [JsonValueKind.Number]),
                ("geeForce", [JsonValueKind.Number]),
                ("dynamicPressureKpa", [JsonValueKind.Number]),
                ("isManned", [JsonValueKind.True, JsonValueKind.False]),
                ("crewNames", [JsonValueKind.Array]),
                ("commNetState", [JsonValueKind.String]),
                ("signalStrength", [JsonValueKind.Number]),
                ("inPlasma", [JsonValueKind.True, JsonValueKind.False]),
                ("masterVolume", [JsonValueKind.Number]),
                ("voiceVolume", [JsonValueKind.Number]),
                ("isPaused", [JsonValueKind.True, JsonValueKind.False]),
                ("inFlight", [JsonValueKind.True, JsonValueKind.False]));

            var roundTrip = ContractValidator.DeserializeStrict<TelemetrySnapshotDto>(json);
            Assert.Equal(commNet, roundTrip.CommNetState);
            Assert.Equal(2, roundTrip.CrewNames.Length);
            Assert.Equal(snap.VesselName, roundTrip.VesselName);
        }
    }

    [Fact]
    [Trait("Category", "SelfCheck")]
    public void T1_F01_FlightEventRequest_CoversAllFlightEventTypes()
    {
        Assert.True(ContractValidator.CanonicalFlightEventTypes.Length >= 10);

        foreach (var evt in ContractValidator.CanonicalFlightEventTypes)
        {
            var req = new FlightEventRequestDto
            {
                EventType = evt,
                TelemetrySnapshot = ContractValidator.CreateSampleTelemetry(),
                Details = $"Test details for {evt}"
            };

            var json = ContractValidator.Serialize(req);
            ContractValidator.AssertRequiredJsonProperties(
                json,
                ("eventType", [JsonValueKind.String]),
                ("telemetrySnapshot", [JsonValueKind.Object]),
                ("details", [JsonValueKind.String]));

            var parsed = ContractValidator.DeserializeStrict<FlightEventRequestDto>(json);
            Assert.Equal(evt, parsed.EventType);
            Assert.Equal(req.Details, parsed.Details);
        }
    }

    [Fact]
    [Trait("Category", "SelfCheck")]
    public void T1_F01_SubtitleItem_IncludesDeEnSpanishAndRoleFields()
    {
        var item = new SubtitleItemDto
        {
            Id = 42,
            TimestampUtc = "2026-12-11T12:00:00Z",
            Speaker = "Jebediah Kerman",
            SpeakerRole = "KerbalPilot",
            DisplayLanguage = "de",
            TextDe = "Stufentrennung bestätigt, volle Leistung auf Stufe zwei.",
            TextEn = "Stage separation confirmed, full thrust on stage two.",
            TextDisplay = "Stufentrennung bestätigt, volle Leistung auf Stufe zwei.",
            SpanishText = "Separación de etapa confirmada, potencia máxima en la segunda etapa.",
            EventType = "StageSeparation",
            CommNetState = "Green",
            DurationSec = 4.5,
            IsProbePing = false,
            AudioDeviceUsed = "CPU"
        };

        var poll = new ChatterPollResponseDto
        {
            Items = [item],
            CurrentCommNetState = "Green",
            AmbienceActive = true
        };

        var json = ContractValidator.Serialize(poll);
        ContractValidator.AssertRequiredJsonProperties(
            json,
            ("items", [JsonValueKind.Array]),
            ("currentCommNetState", [JsonValueKind.String]),
            ("ambienceActive", [JsonValueKind.True]));

        var parsed = ContractValidator.DeserializeStrict<ChatterPollResponseDto>(json);
        Assert.Single(parsed.Items);
        Assert.Equal(42, parsed.Items[0].Id);
        Assert.Equal("KerbalPilot", parsed.Items[0].SpeakerRole);
        Assert.True(ContractValidator.IsKerbalRole(parsed.Items[0].SpeakerRole));
        Assert.Equal(item.TextDe, parsed.Items[0].TextDisplay);
        Assert.False(parsed.Items[0].IsProbePing);
    }

    [Fact]
    [Trait("Category", "SelfCheck")]
    public void T1_F01_ConfigUpdate_SerializesLanguageAndVolumes()
    {
        var cfg = new CompanionConfigUpdateDto
        {
            Language = "en",
            IdleChatterEnabled = true,
            ChatterFrequencySeconds = 18.5,
            AmbienceEnabled = false,
            MasterVolume = 0.75f,
            VoiceVolume = 0.85f
        };

        var json = ContractValidator.Serialize(cfg);
        ContractValidator.AssertRequiredJsonProperties(
            json,
            ("language", [JsonValueKind.String]),
            ("idleChatterEnabled", [JsonValueKind.True]),
            ("chatterFrequencySeconds", [JsonValueKind.Number]),
            ("ambienceEnabled", [JsonValueKind.False]),
            ("masterVolume", [JsonValueKind.Number]),
            ("voiceVolume", [JsonValueKind.Number]));

        var parsed = ContractValidator.DeserializeStrict<CompanionConfigUpdateDto>(json);
        Assert.Equal(cfg, parsed);
    }

    [Fact]
    public async Task T1_F01_LiveEndpoints_ReturnContractCompliantJson()
    {
        await using var companion = await CompanionHarness.StartServeAsync();
        var health = await companion.Client.GetHealthAsync();
        Assert.True(health.Ready);
        Assert.Contains(health.ActiveLanguage, new[] { "de", "en" });

        var cfgStatus = await companion.Client.PostConfigAsync(new CompanionConfigUpdateDto
        {
            Language = "de",
            IdleChatterEnabled = false,
            ChatterFrequencySeconds = 30,
            AmbienceEnabled = true,
            MasterVolume = 1.0f,
            VoiceVolume = 1.0f
        });
        Assert.Equal(HttpStatusCode.OK, cfgStatus);

        var snap = ContractValidator.CreateSampleTelemetry();
        var telStatus = await companion.Client.PostTelemetryAsync(snap);
        Assert.Equal(HttpStatusCode.OK, telStatus);

        var evtStatus = await companion.Client.PostEventAsync(new FlightEventRequestDto
        {
            EventType = "Launch",
            TelemetrySnapshot = snap,
            Details = "Liftoff from KSC LaunchPad"
        });
        Assert.True(evtStatus is HttpStatusCode.OK or HttpStatusCode.Accepted);

        var items = await companion.Client.WaitForNewSubtitlesAsync(0, 1, TimeSpan.FromSeconds(45));
        Assert.NotEmpty(items);
        var sub = items[0];
        Assert.True(sub.Id > 0);
        Assert.False(string.IsNullOrWhiteSpace(sub.Speaker));
        Assert.False(string.IsNullOrWhiteSpace(sub.TextDe));
        Assert.False(string.IsNullOrWhiteSpace(sub.TextEn));
        Assert.False(string.IsNullOrWhiteSpace(sub.TextDisplay));
        Assert.False(string.IsNullOrWhiteSpace(sub.SpanishText));
        Assert.InRange(sub.DurationSec, 1.0, 15.0);
    }
}
