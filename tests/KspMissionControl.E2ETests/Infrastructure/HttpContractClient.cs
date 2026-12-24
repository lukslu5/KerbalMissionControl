using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Xunit.Sdk;

namespace KspMissionControl.E2ETests.Infrastructure;

public sealed record HealthStatusDto
{
    public bool Ready { get; init; }
    public string LlmDevice { get; init; } = string.Empty;
    public string LlmModel { get; init; } = string.Empty;
    public bool LlmCacheHit { get; init; }
    public string TtsDevice { get; init; } = string.Empty;
    public string? TtsFallbackReason { get; init; }
    public string ActiveLanguage { get; init; } = string.Empty;
    public int TotalTransmissions { get; init; }
    public bool AmbiencePlaying { get; init; }
    public long AmbienceFramesGenerated { get; init; }
}

public sealed record TelemetrySnapshotDto
{
    public string VesselName { get; init; } = "Kerbal X";
    public string BodyName { get; init; } = "Kerbin";
    public string Situation { get; init; } = "FLYING";
    public double AltitudeM { get; init; }
    public double SpeedMps { get; init; }
    public double GeeForce { get; init; } = 1.0;
    public double DynamicPressureKpa { get; init; }
    public bool IsManned { get; init; } = true;
    public string[] CrewNames { get; init; } = ["Jebediah Kerman"];
    public string CommNetState { get; init; } = "Green";
    public double SignalStrength { get; init; } = 1.0;
    public bool InPlasma { get; init; }
    public float MasterVolume { get; init; } = 1.0f;
    public float VoiceVolume { get; init; } = 1.0f;
    public bool IsPaused { get; init; }
    public bool InFlight { get; init; } = true;
}

public sealed record FlightEventRequestDto
{
    public string EventType { get; init; } = "Launch";
    public TelemetrySnapshotDto TelemetrySnapshot { get; init; } = new();
    public string Details { get; init; } = string.Empty;
}

public sealed record SubtitleItemDto
{
    public long Id { get; init; }
    public string TimestampUtc { get; init; } = string.Empty;
    public string Speaker { get; init; } = string.Empty;
    public string SpeakerRole { get; init; } = string.Empty;
    public string DisplayLanguage { get; init; } = string.Empty;
    public string TextDe { get; init; } = string.Empty;
    public string TextEn { get; init; } = string.Empty;
    public string TextDisplay { get; init; } = string.Empty;
    public string SpanishText { get; init; } = string.Empty;
    public string EventType { get; init; } = string.Empty;
    public string CommNetState { get; init; } = string.Empty;
    public double DurationSec { get; init; }
    public bool IsProbePing { get; init; }
    public string AudioDeviceUsed { get; init; } = string.Empty;
}

public sealed record ChatterPollResponseDto
{
    public SubtitleItemDto[] Items { get; init; } = [];
    public string CurrentCommNetState { get; init; } = string.Empty;
    public bool AmbienceActive { get; init; }
}

public sealed record CompanionConfigUpdateDto
{
    public string Language { get; init; } = "de";
    public bool IdleChatterEnabled { get; init; } = true;
    public double ChatterFrequencySeconds { get; init; } = 25.0;
    public bool AmbienceEnabled { get; init; } = true;
    public float MasterVolume { get; init; } = 1.0f;
    public float VoiceVolume { get; init; } = 1.0f;
}

public static class ContractValidator
{
    public static readonly string[] CanonicalFlightEventTypes =
    [
        "Launch",
        "Liftoff",
        "MaxQ",
        "StageSeparation",
        "Meco",
        "OrbitAchieved",
        "OrbitEscaped",
        "SoiChanged",
        "LowFuel",
        "HardReentry",
        "PlasmaBlackoutEnter",
        "PlasmaBlackoutExit",
        "Landing",
        "Splashdown",
        "Docking",
        "Undocking",
        "Eva",
        "BoardVessel",
        "ScienceTransmission",
        "Recovery",
        "Crash",
        "IdleChatter",
        "ProbeTelemetry",
        "ManualTest"
    ];

    public static readonly string[] CanonicalCommNetStates =
    [
        "Green",
        "Orange",
        "PlasmaBlackout",
        "NoSignal"
    ];

    public static readonly string[] CanonicalSpeakerRoles =
    [
        "MissionControl",
        "KerbalPilot",
        "KerbalEngineer",
        "KerbalScientist",
        "Probe"
    ];

    public static bool IsKerbalRole(string? speakerRole) =>
        !string.IsNullOrWhiteSpace(speakerRole) &&
        speakerRole.StartsWith("Kerbal", StringComparison.OrdinalIgnoreCase);

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() },
        WriteIndented = false
    };

    public static string Serialize<T>(T value) =>
        JsonSerializer.Serialize(value, JsonOptions);

    public static T DeserializeStrict<T>(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new XunitException($"Expected non-empty JSON for {typeof(T).Name}.");

        T? parsed;
        try
        {
            parsed = JsonSerializer.Deserialize<T>(json, JsonOptions);
        }
        catch (JsonException ex)
        {
            throw new XunitException($"Failed to deserialize {typeof(T).Name}: {ex.Message}\nPayload: {json}");
        }

        if (parsed is null)
            throw new XunitException($"Deserialized {typeof(T).Name} was null.");

        return parsed;
    }

    public static void AssertRequiredJsonProperties(string json, params (string Name, JsonValueKind[] AllowedKinds)[] requirements)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            throw new XunitException($"Expected JSON object root, got {doc.RootElement.ValueKind}.");

        var props = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in doc.RootElement.EnumerateObject())
            props[p.Name] = p.Value;

        foreach (var (name, allowedKinds) in requirements)
        {
            if (!props.TryGetValue(name, out var val))
                throw new XunitException($"Missing required JSON property '{name}' in payload: {json}");

            if (!allowedKinds.Contains(val.ValueKind))
            {
                throw new XunitException(
                    $"JSON property '{name}' had ValueKind '{val.ValueKind}', expected one of [{string.Join(", ", allowedKinds)}]. Payload: {json}");
            }
        }
    }

    public static TelemetrySnapshotDto CreateSampleTelemetry(
        string vesselName = "Kerbal X",
        string bodyName = "Kerbin",
        string situation = "FLYING",
        double altitudeM = 12500,
        double speedMps = 620,
        double geeForce = 2.4,
        double dynamicPressureKpa = 28.5,
        bool isManned = true,
        string[]? crewNames = null,
        string commNetState = "Green",
        double signalStrength = 0.96,
        bool inPlasma = false,
        float masterVolume = 1.0f,
        float voiceVolume = 1.0f,
        bool isPaused = false,
        bool inFlight = true) => new()
        {
            VesselName = vesselName,
            BodyName = bodyName,
            Situation = situation,
            AltitudeM = altitudeM,
            SpeedMps = speedMps,
            GeeForce = geeForce,
            DynamicPressureKpa = dynamicPressureKpa,
            IsManned = isManned,
            CrewNames = crewNames ?? (isManned ? ["Jebediah Kerman"] : []),
            CommNetState = commNetState,
            SignalStrength = signalStrength,
            InPlasma = inPlasma,
            MasterVolume = masterVolume,
            VoiceVolume = voiceVolume,
            IsPaused = isPaused,
            InFlight = inFlight
        };
}

public sealed class HttpContractClient : IDisposable
{
    private readonly HttpClient _http;

    public Uri BaseUri { get; }

    public HttpContractClient(Uri baseUri, TimeSpan? timeout = null)
    {
        BaseUri = baseUri;
        _http = new HttpClient
        {
            BaseAddress = baseUri,
            Timeout = timeout ?? TimeSpan.FromSeconds(60)
        };
    }

    public async Task<(HttpStatusCode Status, string Body)> GetRawAsync(string relativePath, CancellationToken ct = default)
    {
        using var resp = await _http.GetAsync(relativePath, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        return (resp.StatusCode, body);
    }

    public async Task<(HttpStatusCode Status, string Body)> PostRawAsync(string relativePath, string content, string mediaType = "application/json", CancellationToken ct = default)
    {
        using var httpContent = new StringContent(content, Encoding.UTF8, mediaType);
        using var resp = await _http.PostAsync(relativePath, httpContent, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        return (resp.StatusCode, body);
    }

    public async Task<HealthStatusDto> GetHealthAsync(CancellationToken ct = default)
    {
        var (status, body) = await GetRawAsync("/health", ct);
        if (status != HttpStatusCode.OK)
            throw new XunitException($"GET /health returned {(int)status} {status}: {body}");

        ContractValidator.AssertRequiredJsonProperties(
            body,
            ("ready", [JsonValueKind.True, JsonValueKind.False]),
            ("llmDevice", [JsonValueKind.String]),
            ("llmModel", [JsonValueKind.String]),
            ("llmCacheHit", [JsonValueKind.True, JsonValueKind.False]),
            ("ttsDevice", [JsonValueKind.String]),
            ("activeLanguage", [JsonValueKind.String]),
            ("totalTransmissions", [JsonValueKind.Number]));

        return ContractValidator.DeserializeStrict<HealthStatusDto>(body);
    }

    public async Task<HealthStatusDto> WaitUntilReadyAsync(
        TimeSpan timeout,
        CancellationToken ct = default,
        Func<bool>? hasProcessExited = null)
    {
        var deadline = DateTime.UtcNow + timeout;
        Exception? lastError = null;
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            if (hasProcessExited?.Invoke() == true)
                throw new XunitException("Companion process exited before /health became Ready.");

            try
            {
                var health = await GetHealthAsync(ct);
                if (health.Ready)
                    return health;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or XunitException)
            {
                lastError = ex;
            }

            if (hasProcessExited?.Invoke() == true)
                throw new XunitException($"Companion process exited before /health became Ready. Last error: {lastError?.Message}");

            await Task.Delay(250, ct);
        }

        throw new XunitException($"Companion /health did not become Ready within {timeout.TotalSeconds:F1}s. Last error: {lastError?.Message}");
    }

    public async Task<HttpStatusCode> PostTelemetryAsync(TelemetrySnapshotDto snapshot, CancellationToken ct = default)
    {
        var json = ContractValidator.Serialize(snapshot);
        var (status, body) = await PostRawAsync("/telemetry", json, "application/json", ct);
        if (status != HttpStatusCode.OK)
            throw new XunitException($"POST /telemetry returned {(int)status} {status}: {body}");
        return status;
    }

    public async Task<HttpStatusCode> PostEventAsync(FlightEventRequestDto request, CancellationToken ct = default)
    {
        var json = ContractValidator.Serialize(request);
        var (status, body) = await PostRawAsync("/event", json, "application/json", ct);
        if (status != HttpStatusCode.OK && status != HttpStatusCode.Accepted)
            throw new XunitException($"POST /event returned {(int)status} {status}: {body}");
        return status;
    }

    public async Task<ChatterPollResponseDto> PollChatterAsync(long afterId = 0, CancellationToken ct = default)
    {
        var (status, body) = await GetRawAsync($"/chatter/poll?afterId={afterId}", ct);
        if (status != HttpStatusCode.OK)
            throw new XunitException($"GET /chatter/poll?afterId={afterId} returned {(int)status} {status}: {body}");

        ContractValidator.AssertRequiredJsonProperties(
            body,
            ("items", [JsonValueKind.Array]),
            ("currentCommNetState", [JsonValueKind.String]),
            ("ambienceActive", [JsonValueKind.True, JsonValueKind.False]));

        return ContractValidator.DeserializeStrict<ChatterPollResponseDto>(body);
    }

    public async Task<IReadOnlyList<SubtitleItemDto>> WaitForNewSubtitlesAsync(
        long afterId,
        int minCount,
        TimeSpan timeout,
        CancellationToken ct = default)
    {
        var deadline = DateTime.UtcNow + timeout;
        var collected = new List<SubtitleItemDto>();
        var cursor = afterId;

        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            var poll = await PollChatterAsync(cursor, ct);
            foreach (var item in poll.Items.OrderBy(x => x.Id))
            {
                if (item.Id > cursor)
                {
                    collected.Add(item);
                    cursor = item.Id;
                }
            }

            if (collected.Count >= minCount)
                return collected;

            await Task.Delay(250, ct);
        }

        throw new XunitException(
            $"Expected at least {minCount} subtitle(s) with Id > {afterId} within {timeout.TotalSeconds:F1}s, got {collected.Count}.");
    }

    public async Task<HttpStatusCode> PostConfigAsync(CompanionConfigUpdateDto config, CancellationToken ct = default)
    {
        var json = ContractValidator.Serialize(config);
        var (status, body) = await PostRawAsync("/config", json, "application/json", ct);
        if (status != HttpStatusCode.OK)
            throw new XunitException($"POST /config returned {(int)status} {status}: {body}");
        return status;
    }

    public async Task<HttpStatusCode> PostShutdownAsync(CancellationToken ct = default)
    {
        var (status, body) = await PostRawAsync("/shutdown", "{}", "application/json", ct);
        if (status != HttpStatusCode.OK)
            throw new XunitException($"POST /shutdown returned {(int)status} {status}: {body}");
        return status;
    }

    public void Dispose() => _http.Dispose();
}
