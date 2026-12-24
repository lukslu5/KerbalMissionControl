using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using KspMissionControl.Companion.Audio;
using KspMissionControl.Companion.Inference;
using KspMissionControl.Companion.Server;
using KspMissionControl.Contracts;
using Xunit;

namespace KspMissionControl.IntegrationTests;

public sealed class CompanionServerIntegrationTests : IDisposable
{
    private readonly string _tempRoot;

    public CompanionServerIntegrationTests()
    {
        _tempRoot = Path.Combine(AppContext.BaseDirectory, "it_server_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
            // Ignore cleanup failure on test teardown.
        }
    }

    [Fact]
    public async Task HealthEndpoint_ReturnsCamelCaseJson_AndExpectedMetadata()
    {
        await using TestHarness harness = await CreateStartedHarnessAsync();
        using HttpResponseMessage resp = await harness.Http.GetAsync("/health");
        string json = await resp.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement root = doc.RootElement;
        Assert.True(root.TryGetProperty("ready", out JsonElement readyProp) && readyProp.GetBoolean());
        Assert.Equal("NPU", root.GetProperty("llmDevice").GetString());
        Assert.Contains("Qwen", root.GetProperty("llmModel").GetString(), StringComparison.OrdinalIgnoreCase);
        Assert.True(root.GetProperty("llmCacheHit").GetBoolean());
        Assert.Equal("CPU", root.GetProperty("ttsDevice").GetString());
        Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("ttsFallbackReason").GetString()));
        Assert.Equal("en", root.GetProperty("activeLanguage").GetString());
        Assert.Equal(0L, root.GetProperty("totalTransmissions").GetInt64());
    }

    [Fact]
    public async Task TelemetryEventAndPollFlow_ProcessesLaunchAndRespectsAfterId()
    {
        string wavDir = Path.Combine(_tempRoot, "nested", "wav_out");
        await using TestHarness harness = await CreateStartedHarnessAsync(wavOutDir: wavDir);

        var snap = CreateMannedTelemetry();
        HttpResponseMessage telResp = await PostJsonAsync(harness.Http, "/telemetry", snap);
        Assert.Equal(HttpStatusCode.OK, telResp.StatusCode);

        var evt = new FlightEventRequest
        {
            EventType = FlightEventType.Launch,
            TelemetrySnapshot = snap,
            Details = "Booster ignition"
        };
        HttpResponseMessage evtResp = await PostJsonAsync(harness.Http, "/event", evt);
        Assert.Equal(HttpStatusCode.Accepted, evtResp.StatusCode);

        List<SubtitleItem> items = await WaitForItemsAsync(harness.Http, afterId: 0, minCount: 1);
        Assert.Single(items);
        SubtitleItem item = items[0];
        Assert.Equal(FlightEventType.Launch, item.EventType);
        Assert.Equal(SpeakerRole.KerbalPilot, item.SpeakerRole);
        Assert.Equal("Jebediah Kerman", item.Speaker);
        Assert.Equal(CommNetState.Green, item.CommNetState);
        Assert.False(string.IsNullOrWhiteSpace(item.TextDe));
        Assert.False(string.IsNullOrWhiteSpace(item.TextEn));
        Assert.False(string.IsNullOrWhiteSpace(item.SpanishText));
        Assert.True(item.DurationSec > 0.2);

        // Verify PascalCase enum strings on wire JSON
        string pollRaw = await harness.Http.GetStringAsync("/chatter/poll?afterId=0");
        using JsonDocument doc = JsonDocument.Parse(pollRaw);
        Assert.Equal("Green", doc.RootElement.GetProperty("currentCommNetState").GetString());
        Assert.Equal("KerbalPilot", doc.RootElement.GetProperty("items")[0].GetProperty("speakerRole").GetString());

        // Polling after item.Id returns empty items; negative afterId returns from 0
        ChatterPollResponse? emptyPoll = await PollAsync(harness.Http, item.Id);
        Assert.NotNull(emptyPoll);
        Assert.Empty(emptyPoll!.Items);

        ChatterPollResponse? negPoll = await PollAsync(harness.Http, -5);
        Assert.NotNull(negPoll);
        Assert.Single(negPoll!.Items);

        // WAV was auto-created in nested path and is readable with FileShare.None
        string[] wavs = Directory.GetFiles(wavDir, "*.wav");
        Assert.Single(wavs);
        using var exclusive = new FileStream(wavs[0], FileMode.Open, FileAccess.Read, FileShare.None);
        Assert.True(exclusive.Length > 44);
    }

    [Fact]
    public async Task EventCooldown_StillReturns202Accepted_AndDoesNotDuplicateSubtitle()
    {
        await using TestHarness harness = await CreateStartedHarnessAsync();
        var snap = CreateMannedTelemetry();
        var req = new FlightEventRequest
        {
            EventType = FlightEventType.StageSeparation,
            TelemetrySnapshot = snap,
            Details = "Stage 1 separation"
        };

        for (int i = 0; i < 5; i++)
        {
            HttpResponseMessage resp = await PostJsonAsync(harness.Http, "/event", req);
            Assert.Equal(HttpStatusCode.Accepted, resp.StatusCode);
        }

        List<SubtitleItem> items = await WaitForItemsAsync(harness.Http, 0, 1);
        await Task.Delay(300);
        ChatterPollResponse? poll = await PollAsync(harness.Http, 0);
        Assert.NotNull(poll);
        Assert.Single(poll!.Items);
        Assert.Single(items);
    }

    [Fact]
    public async Task AllFourCommNetStates_ProduceExpectedResponsesAndAudioBehaviors()
    {
        string wavDir = Path.Combine(_tempRoot, "wav_commnet");
        await using TestHarness harness = await CreateStartedHarnessAsync(wavOutDir: wavDir);

        // 1. Green
        var greenSnap = CreateMannedTelemetry(CommNetState.Green);
        Assert.Equal(HttpStatusCode.OK, (await PostJsonAsync(harness.Http, "/telemetry", greenSnap)).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await PostJsonAsync(harness.Http, "/event", new FlightEventRequest
        {
            EventType = FlightEventType.Launch,
            TelemetrySnapshot = greenSnap
        })).StatusCode);

        List<SubtitleItem> items1 = await WaitForItemsAsync(harness.Http, 0, 1);
        Assert.Equal(CommNetState.Green, items1[0].CommNetState);

        // 2. Orange
        var orangeSnap = CreateMannedTelemetry(CommNetState.Orange, signalStrength: 0.35);
        Assert.Equal(HttpStatusCode.OK, (await PostJsonAsync(harness.Http, "/telemetry", orangeSnap)).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await PostJsonAsync(harness.Http, "/event", new FlightEventRequest
        {
            EventType = FlightEventType.MaxQ,
            TelemetrySnapshot = orangeSnap
        })).StatusCode);

        List<SubtitleItem> items2 = await WaitForItemsAsync(harness.Http, items1[^1].Id, 1);
        Assert.Equal(CommNetState.Orange, items2[0].CommNetState);

        // 3. PlasmaBlackout
        var plasmaSnap = CreateMannedTelemetry(CommNetState.PlasmaBlackout, inPlasma: true);
        Assert.Equal(HttpStatusCode.OK, (await PostJsonAsync(harness.Http, "/telemetry", plasmaSnap)).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await PostJsonAsync(harness.Http, "/event", new FlightEventRequest
        {
            EventType = FlightEventType.PlasmaBlackoutEnter,
            TelemetrySnapshot = plasmaSnap
        })).StatusCode);

        List<SubtitleItem> items3 = await WaitForItemsAsync(harness.Http, items2[^1].Id, 1);
        Assert.Equal(CommNetState.PlasmaBlackout, items3[0].CommNetState);
        Assert.Contains("Blackout", items3[0].TextEn, StringComparison.OrdinalIgnoreCase);

        // 4. NoSignal -> produces silent subtitle record (no WAV written for NoSignal)
        int wavCountBeforeNoSignal = Directory.GetFiles(wavDir, "*.wav").Length;
        var noSignalSnap = CreateMannedTelemetry(CommNetState.NoSignal, signalStrength: 0.0);
        Assert.Equal(HttpStatusCode.OK, (await PostJsonAsync(harness.Http, "/telemetry", noSignalSnap)).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await PostJsonAsync(harness.Http, "/event", new FlightEventRequest
        {
            EventType = FlightEventType.Meco,
            TelemetrySnapshot = noSignalSnap
        })).StatusCode);

        List<SubtitleItem> items4 = await WaitForItemsAsync(harness.Http, items3[^1].Id, 1);
        Assert.Equal(CommNetState.NoSignal, items4[0].CommNetState);
        Assert.Equal(0.0, items4[0].DurationSec);
        Assert.Equal(wavCountBeforeNoSignal, Directory.GetFiles(wavDir, "*.wav").Length);
    }

    [Fact]
    public async Task LanguageToggle_DeAndEn_UpdatesTextDisplayAndHealth_AndInvalidLanguageDoesNotFail()
    {
        await using TestHarness harness = await CreateStartedHarnessAsync();

        var snap = CreateMannedTelemetry();
        await PostJsonAsync(harness.Http, "/event", new FlightEventRequest
        {
            EventType = FlightEventType.OrbitAchieved,
            TelemetrySnapshot = snap
        });
        await WaitForItemsAsync(harness.Http, 0, 1);

        // Switch to DE
        HttpResponseMessage deResp = await PostJsonAsync(harness.Http, "/config", new CompanionConfigUpdate { Language = "de" });
        Assert.Equal(HttpStatusCode.OK, deResp.StatusCode);

        HealthStatus? healthDe = await GetHealthAsync(harness.Http);
        Assert.Equal("de", healthDe!.ActiveLanguage);

        ChatterPollResponse? pollDe = await PollAsync(harness.Http, 0);
        Assert.Equal(DisplayLanguage.De, pollDe!.Items[0].DisplayLanguage);
        Assert.Equal(pollDe.Items[0].TextDe, pollDe.Items[0].TextDisplay);

        // Invalid language "fr" must not return 500 and preserves "de"
        HttpResponseMessage frResp = await PostJsonAsync(harness.Http, "/config", new CompanionConfigUpdate { Language = "fr" });
        Assert.True((int)frResp.StatusCode < 500);
        HealthStatus? healthStillDe = await GetHealthAsync(harness.Http);
        Assert.Equal("de", healthStillDe!.ActiveLanguage);

        // Switch back to EN
        HttpResponseMessage enResp = await PostJsonAsync(harness.Http, "/config", new CompanionConfigUpdate { Language = "en" });
        Assert.Equal(HttpStatusCode.OK, enResp.StatusCode);
        ChatterPollResponse? pollEn = await PollAsync(harness.Http, 0);
        Assert.Equal(DisplayLanguage.En, pollEn!.Items[0].DisplayLanguage);
        Assert.Equal(pollEn.Items[0].TextEn, pollEn.Items[0].TextDisplay);
    }

    [Fact]
    public async Task UnmannedProbe_And_IdleChatterScheduler_WorkEndToEnd()
    {
        string wavDir = Path.Combine(_tempRoot, "wav_probe_idle");
        var directorOpts = new ChatterDirectorOptions(
            WavOutDir: wavDir,
            IdleChatterEnabled: true,
            ChatterFrequencySeconds: 2.0,
            EnablePeriodicScheduler: true);

        await using TestHarness harness = await CreateStartedHarnessAsync(directorOptions: directorOpts);

        var probeSnap = new TelemetrySnapshot
        {
            VesselName = "Explorer Probe 1",
            BodyName = "Mun",
            Situation = "ORBITING",
            AltitudeM = 42000,
            SpeedMps = 540,
            IsManned = false,
            CommNetState = CommNetState.Green,
            InFlight = true,
            IsPaused = false,
            MasterVolume = 1.0f,
            VoiceVolume = 0.8f
        };

        await PostJsonAsync(harness.Http, "/telemetry", probeSnap);
        await PostJsonAsync(harness.Http, "/event", new FlightEventRequest
        {
            EventType = FlightEventType.ProbeTelemetry,
            TelemetrySnapshot = probeSnap
        });

        // Wait for both explicit ProbeTelemetry and periodic scheduler idle ProbeTelemetry
        List<SubtitleItem> items = await WaitForItemsAsync(harness.Http, 0, minCount: 2, timeout: TimeSpan.FromSeconds(8));
        Assert.All(items, item =>
        {
            Assert.True(item.IsProbePing);
            Assert.Equal(SpeakerRole.Probe, item.SpeakerRole);
            Assert.Equal("Explorer Probe 1", item.Speaker);
        });
    }

    [Fact]
    public async Task WavVolumeScaling_ScalesExportedWavRms_AndZeroMasterSilencesWav()
    {
        string wavDir = Path.Combine(_tempRoot, "wav_volume");
        await using TestHarness harness = await CreateStartedHarnessAsync(wavOutDir: wavDir);

        // Full volume
        var fullSnap = CreateMannedTelemetry(masterVolume: 1.0f, voiceVolume: 1.0f);
        await PostJsonAsync(harness.Http, "/config", new CompanionConfigUpdate { MasterVolume = 1.0f, VoiceVolume = 1.0f });
        await PostJsonAsync(harness.Http, "/telemetry", fullSnap);
        await PostJsonAsync(harness.Http, "/event", new FlightEventRequest
        {
            EventType = FlightEventType.ManualTest,
            TelemetrySnapshot = fullSnap
        });
        List<SubtitleItem> first = await WaitForItemsAsync(harness.Http, 0, 1);

        // Quarter volume
        var lowSnap = CreateMannedTelemetry(masterVolume: 0.25f, voiceVolume: 1.0f);
        await PostJsonAsync(harness.Http, "/config", new CompanionConfigUpdate { MasterVolume = 0.25f, VoiceVolume = 1.0f });
        await PostJsonAsync(harness.Http, "/telemetry", lowSnap);
        await PostJsonAsync(harness.Http, "/event", new FlightEventRequest
        {
            EventType = FlightEventType.ManualTest,
            TelemetrySnapshot = lowSnap
        });
        List<SubtitleItem> second = await WaitForItemsAsync(harness.Http, first[^1].Id, 1);

        // Zero volume probe ping
        var zeroProbe = new TelemetrySnapshot
        {
            VesselName = "Silent Probe",
            IsManned = false,
            InFlight = true,
            CommNetState = CommNetState.Green,
            MasterVolume = 0.0f,
            VoiceVolume = 1.0f
        };
        await PostJsonAsync(harness.Http, "/config", new CompanionConfigUpdate { MasterVolume = 0.0f, VoiceVolume = 1.0f });
        await PostJsonAsync(harness.Http, "/telemetry", zeroProbe);
        await PostJsonAsync(harness.Http, "/event", new FlightEventRequest
        {
            EventType = FlightEventType.ProbeTelemetry,
            TelemetrySnapshot = zeroProbe
        });
        await WaitForItemsAsync(harness.Http, second[^1].Id, 1);

        string[] wavs = Directory.GetFiles(wavDir, "*.wav").OrderBy(p => p, StringComparer.Ordinal).ToArray();
        Assert.Equal(3, wavs.Length);

        WavData fullWav = WavWriter.ReadFromFile(wavs[0]);
        WavData lowWav = WavWriter.ReadFromFile(wavs[1]);
        WavData zeroWav = WavWriter.ReadFromFile(wavs[2]);

        double fullRmsDb = ComputeRmsDbfs(fullWav.Samples);
        double lowRmsDb = ComputeRmsDbfs(lowWav.Samples);
        double zeroPeakDb = ComputePeakDbfs(zeroWav.Samples);

        Assert.True(lowRmsDb <= fullRmsDb - 6.0, $"Expected low volume WAV ({lowRmsDb:F2} dBFS) <= full ({fullRmsDb:F2} dBFS) - 6 dB");
        Assert.True(zeroPeakDb <= -55.0, $"Expected zero-volume WAV peak ({zeroPeakDb:F2} dBFS) <= -55 dBFS");
    }

    [Fact]
    public async Task BadPayloads_WrongContentTypes_AndUnknownRoutes_Return4xxAnd404_Never500()
    {
        await using TestHarness harness = await CreateStartedHarnessAsync();

        // Unknown route -> 404
        HttpResponseMessage notFound = await harness.Http.GetAsync("/nonexistent/route");
        Assert.Equal(HttpStatusCode.NotFound, notFound.StatusCode);

        // Malformed JSON -> 400
        using var badTelemetry = new StringContent("{not-valid-json", Encoding.UTF8, "application/json");
        Assert.Equal(HttpStatusCode.BadRequest, (await harness.Http.PostAsync("/telemetry", badTelemetry)).StatusCode);

        // Empty body -> 400
        using var emptyTelemetry = new StringContent("", Encoding.UTF8, "application/json");
        Assert.Equal(HttpStatusCode.BadRequest, (await harness.Http.PostAsync("/telemetry", emptyTelemetry)).StatusCode);

        // Unquoted NaN -> 400
        using var nanTelemetry = new StringContent("{\"altitudeM\":NaN}", Encoding.UTF8, "application/json");
        Assert.Equal(HttpStatusCode.BadRequest, (await harness.Http.PostAsync("/telemetry", nanTelemetry)).StatusCode);

        // Invalid enum -> 400
        using var badEnum = new StringContent("{\"commNetState\":\"PurpleUnknown\"}", Encoding.UTF8, "application/json");
        HttpResponseMessage enumResp = await harness.Http.PostAsync("/telemetry", badEnum);
        Assert.Equal(HttpStatusCode.BadRequest, enumResp.StatusCode);

        // Wrong content type -> 415
        using var textConfig = new StringContent("language=de", Encoding.UTF8, "text/plain");
        HttpResponseMessage textResp = await harness.Http.PostAsync("/config", textConfig);
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, textResp.StatusCode);

        // Malformed /event -> 400
        using var badEvent = new StringContent("{bad", Encoding.UTF8, "application/json");
        Assert.Equal(HttpStatusCode.BadRequest, (await harness.Http.PostAsync("/event", badEvent)).StatusCode);

        // Non-numeric afterId -> 400
        Assert.Equal(HttpStatusCode.BadRequest, (await harness.Http.GetAsync("/chatter/poll?afterId=abc")).StatusCode);
    }

    [Fact]
    public async Task ConcurrentRequests_NeverDeadlock_AndDuplicateShutdownIsIdempotent()
    {
        await using TestHarness harness = await CreateStartedHarnessAsync();
        var snap = CreateMannedTelemetry();

        var tasks = new List<Task<HttpResponseMessage>>();
        for (int i = 0; i < 20; i++)
        {
            tasks.Add(PostJsonAsync(harness.Http, "/telemetry", snap));
            tasks.Add(harness.Http.GetAsync("/chatter/poll?afterId=0"));
            tasks.Add(PostJsonAsync(harness.Http, "/config", new CompanionConfigUpdate { Language = i % 2 == 0 ? "en" : "de" }));
        }

        HttpResponseMessage[] responses = await Task.WhenAll(tasks);
        Assert.All(responses, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
        foreach (HttpResponseMessage r in responses)
        {
            r.Dispose();
        }

        // Duplicate concurrent shutdown calls both return 200 and trigger callback exactly once
        Task<HttpResponseMessage> s1 = harness.Http.PostAsync("/shutdown", new StringContent("{}", Encoding.UTF8, "application/json"));
        Task<HttpResponseMessage> s2 = harness.Http.PostAsync("/shutdown", new StringContent("", Encoding.UTF8));
        HttpResponseMessage[] shutdownResps = await Task.WhenAll(s1, s2);
        Assert.All(shutdownResps, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));

        bool signaled = await Task.Run(() => harness.ShutdownEvent.Wait(TimeSpan.FromSeconds(3)));
        Assert.True(signaled);
        await Task.Delay(100);
        Assert.Equal(1, harness.ShutdownCallbackCount);
    }

    [Fact]
    public async Task PortAlreadyInUse_SecondServerFailsCleanlyOnStart()
    {
        await using TestHarness first = await CreateStartedHarnessAsync();

        using var playback2 = new AudioPlaybackService(new AudioPlaybackOptions { NoAudioDevice = true });
        await using var director2 = new ChatterDirector(
            new FakeLlmGenerator(),
            new FakeTtsSynthesizer(),
            playback2,
            new ChatterDirectorOptions(EnablePeriodicScheduler: false));
        await using var server2 = new CompanionServer(director2, first.Port, () => { });

        await Assert.ThrowsAnyAsync<Exception>(() => server2.StartAsync());
    }

    private async Task<TestHarness> CreateStartedHarnessAsync(
        string? wavOutDir = null,
        ChatterDirectorOptions? directorOptions = null)
    {
        int port = AllocateFreeLoopbackPort();
        var shutdownEvent = new ManualResetEventSlim(false);
        int callbackCount = 0;

        var playback = new AudioPlaybackService(new AudioPlaybackOptions { NoAudioDevice = true });
        var opts = directorOptions ?? new ChatterDirectorOptions(
            WavOutDir: wavOutDir,
            EnablePeriodicScheduler: false);
        var director = new ChatterDirector(new FakeLlmGenerator(), new FakeTtsSynthesizer(), playback, opts);
        var server = new CompanionServer(
            director,
            port,
            () =>
            {
                Interlocked.Increment(ref callbackCount);
                shutdownEvent.Set();
            });

        await server.StartAsync();
        var http = new HttpClient { BaseAddress = new Uri(server.BaseUrl), Timeout = TimeSpan.FromSeconds(10) };

        return new TestHarness(port, server, director, playback, http, shutdownEvent, () => Volatile.Read(ref callbackCount));
    }

    private static int AllocateFreeLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static TelemetrySnapshot CreateMannedTelemetry(
        CommNetState commNet = CommNetState.Green,
        double signalStrength = 1.0,
        bool inPlasma = false,
        float masterVolume = 1.0f,
        float voiceVolume = 0.7f)
    {
        return new TelemetrySnapshot
        {
            VesselName = "Kerbal X",
            BodyName = "Kerbin",
            Situation = "FLYING",
            AltitudeM = 14500,
            SpeedMps = 480,
            OrbitalSpeedMps = 520,
            GeeForce = 2.1,
            DynamicPressureKpa = 18.5,
            FuelFraction = 0.65,
            IsManned = true,
            CrewNames = ["Jebediah Kerman", "Bill Kerman"],
            CommNetState = commNet,
            SignalStrength = signalStrength,
            InPlasma = inPlasma,
            MasterVolume = masterVolume,
            VoiceVolume = voiceVolume,
            InFlight = true,
            IsPaused = false
        };
    }

    private static Task<HttpResponseMessage> PostJsonAsync<T>(HttpClient http, string path, T payload)
    {
        string json = JsonSerializer.Serialize(payload, CompanionServer.JsonOptions);
        return http.PostAsync(path, new StringContent(json, Encoding.UTF8, "application/json"));
    }

    private static async Task<HealthStatus?> GetHealthAsync(HttpClient http)
    {
        string json = await http.GetStringAsync("/health");
        return JsonSerializer.Deserialize<HealthStatus>(json, CompanionServer.JsonOptions);
    }

    private static async Task<ChatterPollResponse?> PollAsync(HttpClient http, long afterId)
    {
        string json = await http.GetStringAsync($"/chatter/poll?afterId={afterId}");
        return JsonSerializer.Deserialize<ChatterPollResponse>(json, CompanionServer.JsonOptions);
    }

    private static async Task<List<SubtitleItem>> WaitForItemsAsync(
        HttpClient http,
        long afterId,
        int minCount,
        TimeSpan? timeout = null)
    {
        DateTime deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(5));
        while (DateTime.UtcNow < deadline)
        {
            ChatterPollResponse? poll = await PollAsync(http, afterId);
            if (poll != null && poll.Items.Count >= minCount)
            {
                return poll.Items;
            }
            await Task.Delay(50);
        }

        throw new TimeoutException($"Timed out waiting for {minCount} subtitle items afterId={afterId}.");
    }

    private static double ComputeRmsDbfs(float[] samples)
    {
        if (samples.Length == 0)
        {
            return -120.0;
        }

        double sumSq = 0.0;
        for (int i = 0; i < samples.Length; i++)
        {
            double s = samples[i];
            sumSq += s * s;
        }
        double rms = Math.Sqrt(sumSq / samples.Length);
        return rms <= 1e-6 ? -120.0 : 20.0 * Math.Log10(rms);
    }

    private static double ComputePeakDbfs(float[] samples)
    {
        if (samples.Length == 0)
        {
            return -120.0;
        }

        float max = 0f;
        for (int i = 0; i < samples.Length; i++)
        {
            float abs = Math.Abs(samples[i]);
            if (abs > max)
            {
                max = abs;
            }
        }
        return max <= 1e-6f ? -120.0 : 20.0 * Math.Log10(max);
    }

    private sealed class TestHarness : IAsyncDisposable
    {
        private readonly Func<int> _getCallbackCount;

        public TestHarness(
            int port,
            CompanionServer server,
            ChatterDirector director,
            AudioPlaybackService playback,
            HttpClient http,
            ManualResetEventSlim shutdownEvent,
            Func<int> getCallbackCount)
        {
            Port = port;
            Server = server;
            Director = director;
            Playback = playback;
            Http = http;
            ShutdownEvent = shutdownEvent;
            _getCallbackCount = getCallbackCount;
        }

        public int Port { get; }
        public CompanionServer Server { get; }
        public ChatterDirector Director { get; }
        public AudioPlaybackService Playback { get; }
        public HttpClient Http { get; }
        public ManualResetEventSlim ShutdownEvent { get; }
        public int ShutdownCallbackCount => _getCallbackCount();

        public async ValueTask DisposeAsync()
        {
            Http.Dispose();
            await Server.DisposeAsync();
            await Director.DisposeAsync();
            await Playback.DisposeAsync();
            ShutdownEvent.Dispose();
        }
    }

    private sealed class FakeLlmGenerator : ILlmTextGenerator
    {
        public bool IsReady => true;
        public string ActiveDevice => "NPU";
        public string DeviceFullName => "Intel(R) AI Boost";
        public string ModelName => "Qwen2.5-1.5B-Instruct-int4-ov";
        public bool CacheHit => true;
        public long LoadTimeMs => 5;
        public string? InitError => null;

        public Task<LlmChatterResult> GenerateChatterAsync(
            FlightEventType eventType,
            TelemetrySnapshot telemetry,
            SpeakerRole speakerRole,
            string speakerName,
            string? details,
            DisplayLanguage activeLanguage,
            CancellationToken ct = default)
        {
            return Task.FromResult(LlmFallbackTemplates.Generate(
                eventType, telemetry, speakerRole, speakerName, details, "fake", ActiveDevice, CacheHit));
        }
    }

    private sealed class FakeTtsSynthesizer : ISpeechSynthesizer
    {
        public bool IsReady => true;
        public string TtsDevice => "CPU";
        public string TtsFallbackReason => "OpenVINO NPU probe rejected dynamic Piper VITS ONNX; using sherpa-onnx CPU.";
        public string? InitError => null;

        public Task<TtsSynthesisResult> SynthesizeAsync(
            string spanishText,
            SpeakerRole speakerRole,
            string? speakerName = null,
            CancellationToken ct = default)
        {
            const int sr = KerbaleseDsp.SampleRate;
            int len = (int)(0.9 * sr);
            float[] samples = new float[len];
            double f0 = speakerRole == SpeakerRole.MissionControl ? 125.0 : 150.0;
            for (int i = 0; i < len; i++)
            {
                double t = (double)i / sr;
                double env = Math.Sin(Math.PI * (i % 11025) / 11025.0);
                samples[i] = (float)(0.45 * env * (
                    0.6 * Math.Sin(2.0 * Math.PI * f0 * t) +
                    0.3 * Math.Sin(2.0 * Math.PI * 2.0 * f0 * t)));
            }
            return Task.FromResult(new TtsSynthesisResult(samples, sr, "fake-es", 0, TtsDevice, TtsFallbackReason));
        }
    }
}
