using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using KspMissionControl.Contracts;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Xunit;
using StjSerializer = System.Text.Json.JsonSerializer;

namespace KspMissionControl.UnitTests;

public sealed class ContractsSerializationTests
{
    private static readonly JsonSerializerOptions StjStringEnumOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private static readonly JsonSerializerOptions StjIntEnumOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private static readonly JsonSerializerSettings NewtonsoftStringEnumSettings = new()
    {
        Converters = { new StringEnumConverter() }
    };

    private static readonly JsonSerializerSettings NewtonsoftIntEnumSettings = new();

    [Fact]
    public void ContractsAssembly_HasZeroExternalNuGetDependencies()
    {
        var referenced = typeof(TelemetrySnapshot)
            .Assembly
            .GetReferencedAssemblies()
            .Select(a => a.Name)
            .ToArray();

        Assert.Single(referenced);
        Assert.Equal("netstandard", referenced[0]);
    }

    [Fact]
    public void DisplayLanguageExtensions_ParsesCodesAndNormalizes()
    {
        Assert.Equal("de", DisplayLanguage.De.ToCode());
        Assert.Equal("en", DisplayLanguage.En.ToCode());

        Assert.Equal(DisplayLanguage.De, DisplayLanguageExtensions.ParseOrDefault("de"));
        Assert.Equal(DisplayLanguage.De, DisplayLanguageExtensions.ParseOrDefault(" DE-de "));
        Assert.Equal(DisplayLanguage.De, DisplayLanguageExtensions.ParseOrDefault("Deutsch"));
        Assert.Equal(DisplayLanguage.En, DisplayLanguageExtensions.ParseOrDefault("en"));
        Assert.Equal(DisplayLanguage.En, DisplayLanguageExtensions.ParseOrDefault("EN-US"));
        Assert.Equal(DisplayLanguage.De, DisplayLanguageExtensions.ParseOrDefault("invalid", DisplayLanguage.De));

        Assert.False(DisplayLanguageExtensions.TryParse("fr", out _));
        Assert.True(DisplayLanguageExtensions.TryParse("de", out var parsedDe));
        Assert.Equal(DisplayLanguage.De, parsedDe);
    }

    [Fact]
    public void TelemetrySnapshot_And_FlightEventRequest_RoundTripAcrossSystemTextJsonAndNewtonsoft()
    {
        var request = new FlightEventRequest
        {
            EventType = FlightEventType.StageSeparation,
            Details = "Booster decouple at 42 km",
            TelemetrySnapshot = new TelemetrySnapshot
            {
                VesselName = "Kerbal X",
                BodyName = "Kerbin",
                Situation = "FLYING",
                AltitudeM = 42150.5,
                SpeedMps = 1480.2,
                OrbitalSpeedMps = 1650.7,
                GeeForce = 2.85,
                DynamicPressureKpa = 12.4,
                FuelFraction = 0.42,
                IsManned = true,
                CrewNames = { "Jebediah Kerman", "Valentina Kerman" },
                CommNetState = CommNetState.Orange,
                SignalStrength = 0.61,
                InPlasma = false,
                MasterVolume = 0.9f,
                VoiceVolume = 0.8f,
                IsPaused = false,
                InFlight = true
            }
        };

        // STJ -> Newtonsoft (string enums)
        string stjJson = StjSerializer.Serialize(request, StjStringEnumOptions);
        var fromStjToNewtonsoft = JsonConvert.DeserializeObject<FlightEventRequest>(stjJson, NewtonsoftStringEnumSettings);
        Assert.NotNull(fromStjToNewtonsoft);
        Assert.Equal(FlightEventType.StageSeparation, fromStjToNewtonsoft!.EventType);
        Assert.Equal("Kerbal X", fromStjToNewtonsoft.TelemetrySnapshot.VesselName);
        Assert.Equal(CommNetState.Orange, fromStjToNewtonsoft.TelemetrySnapshot.CommNetState);
        Assert.Equal(2, fromStjToNewtonsoft.TelemetrySnapshot.CrewNames.Count);
        Assert.Equal(0.42, fromStjToNewtonsoft.TelemetrySnapshot.FuelFraction, 4);

        // Newtonsoft -> STJ (string enums)
        string nsoftJson = JsonConvert.SerializeObject(fromStjToNewtonsoft, NewtonsoftStringEnumSettings);
        var fromNewtonsoftToStj = StjSerializer.Deserialize<FlightEventRequest>(nsoftJson, StjStringEnumOptions);
        Assert.NotNull(fromNewtonsoftToStj);
        Assert.Equal(request.Details, fromNewtonsoftToStj!.Details);
        Assert.Equal(FlightEventType.StageSeparation, fromNewtonsoftToStj.EventType);
        Assert.Equal(CommNetState.Orange, fromNewtonsoftToStj.TelemetrySnapshot.CommNetState);

        // Integer enum cross-roundtrip
        string intJson = JsonConvert.SerializeObject(request, NewtonsoftIntEnumSettings);
        var fromIntStj = StjSerializer.Deserialize<FlightEventRequest>(intJson, StjIntEnumOptions);
        Assert.NotNull(fromIntStj);
        Assert.Equal(FlightEventType.StageSeparation, fromIntStj!.EventType);
        Assert.Equal(CommNetState.Orange, fromIntStj.TelemetrySnapshot.CommNetState);
    }

    [Fact]
    public void SubtitlePollAndHealthDtos_RoundTripAcrossSerializers()
    {
        var poll = new ChatterPollResponse
        {
            CurrentCommNetState = CommNetState.Green,
            AmbienceActive = true,
            Items =
            {
                new SubtitleItem
                {
                    Id = 42,
                    Speaker = "Valentina Kerman",
                    SpeakerRole = SpeakerRole.KerbalPilot,
                    DisplayLanguage = DisplayLanguage.De,
                    TextDe = "Stufentrennung bestätigt, Kurs stabil.",
                    TextEn = "Stage separation confirmed, attitude nominal.",
                    TextDisplay = "Stufentrennung bestätigt, Kurs stabil.",
                    SpanishText = "Separación de etapa confirmada, rumbo estable.",
                    EventType = FlightEventType.StageSeparation,
                    CommNetState = CommNetState.Green,
                    DurationSec = 4.3,
                    IsProbePing = false,
                    AudioDeviceUsed = "Headless"
                }
            }
        };

        string stjPoll = StjSerializer.Serialize(poll, StjStringEnumOptions);
        var nsoftPoll = JsonConvert.DeserializeObject<ChatterPollResponse>(stjPoll, NewtonsoftStringEnumSettings);
        Assert.NotNull(nsoftPoll);
        Assert.True(nsoftPoll!.AmbienceActive);
        Assert.Single(nsoftPoll.Items);
        Assert.Equal(SpeakerRole.KerbalPilot, nsoftPoll.Items[0].SpeakerRole);
        Assert.Equal(DisplayLanguage.De, nsoftPoll.Items[0].DisplayLanguage);
        Assert.Equal("Valentina Kerman", nsoftPoll.Items[0].Speaker);

        var health = new HealthStatus
        {
            Ready = true,
            LlmDevice = "NPU",
            LlmModel = "Qwen2.5-1.5B-Instruct-int4-ov",
            LlmCacheHit = true,
            TtsDevice = "CPU",
            TtsFallbackReason = "Piper model dynamic shape unsupported on NPU",
            ActiveLanguage = "de",
            TotalTransmissions = 17
        };

        string nsoftHealth = JsonConvert.SerializeObject(health, NewtonsoftStringEnumSettings);
        var stjHealth = StjSerializer.Deserialize<HealthStatus>(nsoftHealth, StjStringEnumOptions);
        Assert.NotNull(stjHealth);
        Assert.True(stjHealth!.Ready);
        Assert.Equal("NPU", stjHealth.LlmDevice);
        Assert.Equal("CPU", stjHealth.TtsDevice);
        Assert.Equal(17, stjHealth.TotalTransmissions);
    }

    [Fact]
    public void CompanionConfigUpdate_PartialJsonPreservesNullsOnOmittedFields()
    {
        const string partialJson = "{\"Language\":\"de\"}";

        var fromStj = StjSerializer.Deserialize<CompanionConfigUpdate>(partialJson, StjStringEnumOptions);
        Assert.NotNull(fromStj);
        Assert.Equal("de", fromStj!.Language);
        Assert.Equal(DisplayLanguage.De, fromStj.GetDisplayLanguage());
        Assert.Null(fromStj.IdleChatterEnabled);
        Assert.Null(fromStj.ChatterFrequencySeconds);
        Assert.Null(fromStj.AmbienceEnabled);
        Assert.Null(fromStj.MasterVolume);
        Assert.Null(fromStj.VoiceVolume);

        var fromNewtonsoft = JsonConvert.DeserializeObject<CompanionConfigUpdate>(partialJson);
        Assert.NotNull(fromNewtonsoft);
        Assert.Equal("de", fromNewtonsoft!.Language);
        Assert.Null(fromNewtonsoft.MasterVolume);
    }
}
