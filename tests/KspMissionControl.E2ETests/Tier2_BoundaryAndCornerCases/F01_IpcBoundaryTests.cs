using System.Net;
using System.Text.Json;
using KspMissionControl.E2ETests.Infrastructure;
using Xunit;

namespace KspMissionControl.E2ETests.Tier2_BoundaryAndCornerCases;

[Trait("Tier", "Tier2")]
[Trait("Feature", "F01")]
public sealed class F01_IpcBoundaryTests
{
    [Fact]
    public async Task T2_F01_MalformedJson_Returns400WithoutCrashingCompanion()
    {
        await using var companion = await CompanionHarness.StartServeAsync();

        var (telStatus, _) = await companion.Client.PostRawAsync("/telemetry", "{not-valid-json");
        Assert.Equal(HttpStatusCode.BadRequest, telStatus);

        var (evtStatus, _) = await companion.Client.PostRawAsync("/event", "{\"eventType\": [123");
        Assert.Equal(HttpStatusCode.BadRequest, evtStatus);

        var health = await companion.Client.GetHealthAsync();
        Assert.True(health.Ready);
    }

    [Fact]
    public async Task T2_F01_EmptyBodyAndWrongContentType_HandledGracefully()
    {
        await using var companion = await CompanionHarness.StartServeAsync();

        var (emptyStatus, _) = await companion.Client.PostRawAsync("/telemetry", string.Empty, "application/json");
        Assert.True((int)emptyStatus is >= 400 and < 500, $"Expected 4xx on empty body, got {(int)emptyStatus}");

        var (plainStatus, _) = await companion.Client.PostRawAsync("/config", "language=en", "text/plain");
        Assert.True((int)plainStatus is >= 400 and < 500, $"Expected 4xx on text/plain body, got {(int)plainStatus}");

        var health = await companion.Client.GetHealthAsync();
        Assert.True(health.Ready);
    }

    [Fact]
    public async Task T2_F01_TelemetryWithNaNOrNegativeAltitude_SanitizedOrRejected()
    {
        await using var companion = await CompanionHarness.StartServeAsync();

        var extremeJson = """
        {
          "vesselName": "Boundary Probe",
          "bodyName": "Kerbin",
          "situation": "FLYING",
          "altitudeM": -500.0,
          "speedMps": 0.0,
          "geeForce": 0.0,
          "dynamicPressureKpa": 0.0,
          "isManned": false,
          "crewNames": [],
          "commNetState": "Green",
          "signalStrength": 1.0,
          "inPlasma": false,
          "masterVolume": 1.0,
          "voiceVolume": 1.0,
          "isPaused": false,
          "inFlight": true
        }
        """;
        var (negStatus, _) = await companion.Client.PostRawAsync("/telemetry", extremeJson);
        Assert.True((int)negStatus is 200 or 400, $"Expected 200 or 400 for negative altitude, got {(int)negStatus}");

        var (nanStatus, _) = await companion.Client.PostRawAsync("/telemetry", extremeJson.Replace("-500.0", "NaN"));
        Assert.True((int)nanStatus is >= 400 and < 500, $"Expected 4xx for unquoted NaN JSON, got {(int)nanStatus}");

        var health = await companion.Client.GetHealthAsync();
        Assert.True(health.Ready);
    }

    [Fact]
    [Trait("Category", "SelfCheck")]
    public void T2_F01_UnicodeGermanUmlautsAndSpanishAccents_RoundTripUtf8()
    {
        var item = new SubtitleItemDto
        {
            Id = 77,
            TimestampUtc = "2026-12-11T12:34:56Z",
            Speaker = "Valentina Kerman",
            SpeakerRole = "KerbalPilot",
            DisplayLanguage = "de",
            TextDe = "Achtung! Höhe überschreitet Grenze — Triebwerk prüft Düse (groß).",
            TextEn = "Warning! Altitude exceeds limit — engine checking nozzle.",
            TextDisplay = "Achtung! Höhe überschreitet Grenze — Triebwerk prüft Düse (groß).",
            SpanishText = "¡Atención! Altitud crítica en órbita, comprobación rápida del propulsor ñ.",
            EventType = "MaxQ",
            CommNetState = "Green",
            DurationSec = 4.2,
            IsProbePing = false,
            AudioDeviceUsed = "CPU"
        };

        var json = ContractValidator.Serialize(item);
        var roundTrip = ContractValidator.DeserializeStrict<SubtitleItemDto>(json);

        Assert.Equal(item.TextDe, roundTrip.TextDe);
        Assert.Equal(item.SpanishText, roundTrip.SpanishText);
        Assert.Contains("äöüß".Intersect("Achtung! Höhe überschreitet Grenze — Triebwerk prüft Düse (groß).").ToArray(), _ => true);
        Assert.Contains("¡", roundTrip.SpanishText);
        Assert.Contains("ñ", roundTrip.SpanishText);
    }

    [Fact]
    [Trait("Category", "SelfCheck")]
    public void T2_F01_HugeCrewList50Kerbals_SerializesWithinBounds()
    {
        var crew = Enumerable.Range(1, 50).Select(i => $"Kerbal_{i:D2} Kerman").ToArray();
        var snap = ContractValidator.CreateSampleTelemetry(isManned: true, crewNames: crew);

        var json = ContractValidator.Serialize(snap);
        Assert.True(json.Length < 8192, $"Serialized 50-crew telemetry unexpectedly huge: {json.Length} chars");

        var roundTrip = ContractValidator.DeserializeStrict<TelemetrySnapshotDto>(json);
        Assert.Equal(50, roundTrip.CrewNames.Length);
        Assert.Equal("Kerbal_01 Kerman", roundTrip.CrewNames[0]);
        Assert.Equal("Kerbal_50 Kerman", roundTrip.CrewNames[49]);
    }
}
