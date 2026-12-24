using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using KspMissionControl.Companion.Audio;
using KspMissionControl.Contracts;

namespace KspMissionControl.Companion.Inference;

public sealed record ChatterDirectorOptions(
    string? WavOutDir = null,
    DisplayLanguage DefaultLanguage = DisplayLanguage.En,
    bool IdleChatterEnabled = true,
    double ChatterFrequencySeconds = 28.0,
    bool AmbienceEnabled = true,
    int MaxHistoryItems = 200,
    int MaxQueueDepth = 12,
    int Seed = 1337,
    bool EnablePeriodicScheduler = true,
    double EventCooldownSeconds = 2.5,
    double AlertCooldownSeconds = 15.0);

public sealed class ChatterDirector : IAsyncDisposable, IDisposable
{
    private sealed record QueuedEvent(FlightEventRequest Request, int Priority, long Sequence, DateTime EnqueuedUtc);

    private readonly ILlmTextGenerator _llm;
    private readonly ISpeechSynthesizer _tts;
    private readonly AudioPlaybackService _audioPlayback;
    private readonly ChatterDirectorOptions _options;
    private readonly Action<string> _log;

    private readonly object _stateLock = new();
    private readonly object _ambienceFileLock = new();
    private readonly PriorityQueue<QueuedEvent, (int NegPriority, long Sequence)> _queue = new();
    private readonly SemaphoreSlim _queueSignal = new(0);
    private readonly SemaphoreSlim _processLock = new(1, 1);
    private readonly Dictionary<FlightEventType, DateTime> _lastAcceptedUtc = new();
    private readonly List<SubtitleItem> _history = new();
    private readonly CancellationTokenSource _shutdownCts = new();
    private readonly Task _workerTask;
    private readonly Task? _schedulerTask;

    private TelemetrySnapshot _latestTelemetry = new();
    private DisplayLanguage _activeLanguage;
    private bool _idleChatterEnabled;
    private double _chatterFrequencySeconds;
    private bool _ambienceEnabled;
    private float _masterVolume = 1.0f;
    private float _voiceVolume = 0.7f;
    private long _nextSubtitleId;
    private long _nextQueueSeq;
    private long _speakerRotation;
    private long _totalTransmissions;
    private DateTime _lastTransmissionUtc = DateTime.UtcNow;
    private DateTime _nextIdleAllowedUtc;
    private int _activeProcessCalls;
    private TaskCompletionSource? _processDrainTcs;
    private bool _ambienceWavExported;
    private float _lastExportedAmbienceGain = -1f;
    private bool _disposed;

    public ChatterDirector(
        ILlmTextGenerator llm,
        ISpeechSynthesizer tts,
        AudioPlaybackService audioPlayback,
        ChatterDirectorOptions? options = null,
        Action<string>? log = null)
    {
        _llm = llm ?? throw new ArgumentNullException(nameof(llm));
        _tts = tts ?? throw new ArgumentNullException(nameof(tts));
        _audioPlayback = audioPlayback ?? throw new ArgumentNullException(nameof(audioPlayback));
        _options = options ?? new ChatterDirectorOptions();
        _log = log ?? (_ => { });

        _activeLanguage = _options.DefaultLanguage;
        _idleChatterEnabled = _options.IdleChatterEnabled;
        _chatterFrequencySeconds = ClampChatterFrequency(_options.ChatterFrequencySeconds);
        _ambienceEnabled = _options.AmbienceEnabled;
        _nextIdleAllowedUtc = ComputeNextIdleTimeUtc(DateTime.UtcNow, _chatterFrequencySeconds, _options.Seed);

        _workerTask = Task.Run(ProcessQueueLoopAsync);
        if (_options.EnablePeriodicScheduler)
        {
            _schedulerTask = Task.Run(IdleSchedulerLoopAsync);
        }
        SyncAmbienceState();
    }

    public DisplayLanguage ActiveLanguage
    {
        get { lock (_stateLock) return _activeLanguage; }
    }

    public bool IdleChatterEnabled
    {
        get { lock (_stateLock) return _idleChatterEnabled; }
    }

    public double ChatterFrequencySeconds
    {
        get { lock (_stateLock) return _chatterFrequencySeconds; }
    }

    public bool AmbienceEnabled
    {
        get { lock (_stateLock) return _ambienceEnabled; }
    }

    public void UpdateTelemetry(TelemetrySnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        float master;
        float voice;
        bool paused;

        lock (_stateLock)
        {
            _latestTelemetry = CloneTelemetry(snapshot);
            if (float.IsFinite(snapshot.MasterVolume))
            {
                _masterVolume = Math.Clamp(snapshot.MasterVolume, 0f, 1f);
            }
            if (float.IsFinite(snapshot.VoiceVolume))
            {
                _voiceVolume = Math.Clamp(snapshot.VoiceVolume, 0f, 1f);
            }
            master = _masterVolume;
            voice = _voiceVolume;
            paused = snapshot.IsPaused;
        }

        _audioPlayback.SetVolumes(master, voice);
        _audioPlayback.SetPaused(paused);
        SyncAmbienceState();
    }

    public void ApplyConfig(CompanionConfigUpdate update)
    {
        ArgumentNullException.ThrowIfNull(update);

        float? newMaster = null;
        float? newVoice = null;

        lock (_stateLock)
        {
            if (DisplayLanguageExtensions.TryParse(update.Language, out DisplayLanguage parsed))
            {
                _activeLanguage = parsed;
            }

            if (update.IdleChatterEnabled.HasValue)
            {
                _idleChatterEnabled = update.IdleChatterEnabled.Value;
            }

            if (update.ChatterFrequencySeconds.HasValue && double.IsFinite(update.ChatterFrequencySeconds.Value))
            {
                _chatterFrequencySeconds = ClampChatterFrequency(update.ChatterFrequencySeconds.Value);
                _nextIdleAllowedUtc = ComputeNextIdleTimeUtc(_lastTransmissionUtc, _chatterFrequencySeconds, (int)(_nextSubtitleId + _options.Seed));
            }

            if (update.AmbienceEnabled.HasValue)
            {
                _ambienceEnabled = update.AmbienceEnabled.Value;
            }

            if (update.MasterVolume.HasValue && float.IsFinite(update.MasterVolume.Value))
            {
                _masterVolume = Math.Clamp(update.MasterVolume.Value, 0f, 1f);
                newMaster = _masterVolume;
            }

            if (update.VoiceVolume.HasValue && float.IsFinite(update.VoiceVolume.Value))
            {
                _voiceVolume = Math.Clamp(update.VoiceVolume.Value, 0f, 1f);
                newVoice = _voiceVolume;
            }
        }

        if (newMaster.HasValue || newVoice.HasValue)
        {
            float m;
            float v;
            lock (_stateLock)
            {
                m = _masterVolume;
                v = _voiceVolume;
            }
            _audioPlayback.SetVolumes(m, v);
        }

        SyncAmbienceState();
    }

    public bool EnqueueEvent(FlightEventRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (_disposed || request.EventType == FlightEventType.None)
        {
            return false;
        }

        DateTime now = DateTime.UtcNow;
        int priority = GetPriority(request.EventType);

        lock (_stateLock)
        {
            if (_disposed)
            {
                return false;
            }

            if (IsInCooldownLocked(request.EventType, now))
            {
                return false;
            }

            if (_queue.Count >= Math.Max(1, _options.MaxQueueDepth))
            {
                if (priority <= 0 || !TryDropLowestPriorityIfLowerLocked(priority))
                {
                    return false;
                }
            }

            _lastAcceptedUtc[request.EventType] = now;
            long seq = Interlocked.Increment(ref _nextQueueSeq);
            _queue.Enqueue(new QueuedEvent(CloneRequest(request), priority, seq, now), (-priority, seq));
            _queueSignal.Release();
        }

        return true;
    }

    public async Task<SubtitleItem?> ProcessEventNowAsync(
        FlightEventRequest request,
        bool enforceCooldown = false,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        CancellationToken shutdownToken;
        lock (_stateLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (request.EventType == FlightEventType.None)
            {
                return null;
            }

            if (enforceCooldown)
            {
                DateTime now = DateTime.UtcNow;
                if (IsInCooldownLocked(request.EventType, now))
                {
                    return null;
                }
                _lastAcceptedUtc[request.EventType] = now;
            }

            _activeProcessCalls++;
            shutdownToken = _shutdownCts.Token;
        }

        bool lockAcquired = false;
        CancellationTokenSource? linkedCts = null;
        try
        {
            linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, shutdownToken);
            CancellationToken effectiveCt = linkedCts.Token;

            await _processLock.WaitAsync(effectiveCt).ConfigureAwait(false);
            lockAcquired = true;

            if (_disposed)
            {
                throw new ObjectDisposedException(GetType().FullName);
            }

            return await ExecuteEventCoreAsync(request, effectiveCt).ConfigureAwait(false);
        }
        finally
        {
            if (lockAcquired)
            {
                _processLock.Release();
            }

            linkedCts?.Dispose();

            lock (_stateLock)
            {
                _activeProcessCalls--;
                if (_activeProcessCalls == 0 && _processDrainTcs != null)
                {
                    _processDrainTcs.TrySetResult();
                }
            }
        }
    }

    public ChatterPollResponse GetChatterSince(long afterId)
    {
        long threshold = Math.Max(0, afterId);
        lock (_stateLock)
        {
            DisplayLanguage lang = _activeLanguage;
            CommNetState commNet = GetEffectiveCommNetState(_latestTelemetry);
            bool ambienceActive = _ambienceEnabled &&
                                  _latestTelemetry.InFlight &&
                                  !_latestTelemetry.IsPaused &&
                                  commNet != CommNetState.NoSignal;

            var items = new List<SubtitleItem>();
            foreach (SubtitleItem item in _history)
            {
                if (item.Id > threshold)
                {
                    items.Add(ProjectLanguageCopy(item, lang));
                }
            }

            return new ChatterPollResponse
            {
                Items = items,
                CurrentCommNetState = commNet,
                AmbienceActive = ambienceActive
            };
        }
    }

    public HealthStatus GetHealthStatus()
    {
        lock (_stateLock)
        {
            return new HealthStatus
            {
                Ready = _llm.IsReady && _tts.IsReady,
                LlmDevice = _llm.ActiveDevice,
                LlmModel = _llm.ModelName,
                LlmCacheHit = _llm.CacheHit,
                TtsDevice = _tts.TtsDevice,
                TtsFallbackReason = _tts.TtsFallbackReason,
                ActiveLanguage = _activeLanguage.ToCode(),
                TotalTransmissions = Volatile.Read(ref _totalTransmissions),
                AmbiencePlaying = _audioPlayback.IsAmbiencePlaying,
                AmbienceFramesGenerated = _audioPlayback.AmbienceFramesGenerated
            };
        }
    }

    public static int GetPriority(FlightEventType eventType) => eventType switch
    {
        FlightEventType.Crash => 3,
        FlightEventType.HardReentry => 3,
        FlightEventType.PlasmaBlackoutEnter => 3,
        FlightEventType.PlasmaBlackoutExit => 3,
        FlightEventType.LowFuel => 3,

        FlightEventType.Launch => 2,
        FlightEventType.Liftoff => 2,
        FlightEventType.MaxQ => 2,
        FlightEventType.StageSeparation => 2,
        FlightEventType.Meco => 2,
        FlightEventType.OrbitAchieved => 2,
        FlightEventType.OrbitEscaped => 2,
        FlightEventType.SoiChanged => 2,
        FlightEventType.Landing => 2,
        FlightEventType.Splashdown => 2,
        FlightEventType.Docking => 2,
        FlightEventType.Undocking => 2,
        FlightEventType.Recovery => 2,
        FlightEventType.ManualTest => 2,

        FlightEventType.Eva => 1,
        FlightEventType.BoardVessel => 1,
        FlightEventType.ScienceTransmission => 1,

        FlightEventType.IdleChatter => 0,
        FlightEventType.ProbeTelemetry => 0,
        _ => 0
    };

    public static (SpeakerRole Role, string SpeakerName, bool IsProbePing) ResolveSpeaker(
        FlightEventType eventType,
        TelemetrySnapshot telemetry,
        long rotationIndex)
    {
        ArgumentNullException.ThrowIfNull(telemetry);

        if (!telemetry.IsManned)
        {
            if (eventType is FlightEventType.ProbeTelemetry or FlightEventType.IdleChatter or FlightEventType.ScienceTransmission)
            {
                string probeName = string.IsNullOrWhiteSpace(telemetry.VesselName) ? "Probe" : telemetry.VesselName.Trim();
                return (SpeakerRole.Probe, probeName, true);
            }

            return (SpeakerRole.MissionControl, "CapCom", false);
        }

        bool isGroundControlEvent = eventType is
            FlightEventType.MaxQ or
            FlightEventType.Meco or
            FlightEventType.LowFuel or
            FlightEventType.HardReentry or
            FlightEventType.PlasmaBlackoutEnter or
            FlightEventType.PlasmaBlackoutExit or
            FlightEventType.Recovery;

        if (isGroundControlEvent)
        {
            return (SpeakerRole.MissionControl, "CapCom", false);
        }

        // Launch and OrbitAchieved on manned vessels MUST route to Kerbal crew (TEST_READY alignment)
        bool isCrewPrimaryEvent = eventType is
            FlightEventType.Launch or
            FlightEventType.OrbitAchieved or
            FlightEventType.Eva or
            FlightEventType.BoardVessel or
            FlightEventType.Docking or
            FlightEventType.Undocking or
            FlightEventType.Landing or
            FlightEventType.Splashdown or
            FlightEventType.ScienceTransmission or
            FlightEventType.Crash;

        if (!isCrewPrimaryEvent && (rotationIndex % 2 != 0))
        {
            return (SpeakerRole.MissionControl, "CapCom", false);
        }

        List<string>? crew = telemetry.CrewNames?.Where(n => !string.IsNullOrWhiteSpace(n)).ToList();
        if (crew == null || crew.Count == 0)
        {
            return (SpeakerRole.KerbalPilot, "Jebediah Kerman", false);
        }

        long safeRotation = rotationIndex == long.MinValue ? 0 : Math.Abs(rotationIndex);
        long crewRotation = isCrewPrimaryEvent ? safeRotation : (safeRotation / 2);
        int crewIdx = (int)(crewRotation % crew.Count);
        string crewName = crew[crewIdx].Trim();
        SpeakerRole crewRole = InferCrewRole(crewName);
        return (crewRole, crewName, false);
    }

    private static SpeakerRole InferCrewRole(string crewName)
    {
        string lower = crewName.ToLowerInvariant();
        if (lower.Contains("bill", StringComparison.Ordinal))
        {
            return SpeakerRole.KerbalEngineer;
        }

        if (lower.Contains("bob", StringComparison.Ordinal))
        {
            return SpeakerRole.KerbalScientist;
        }

        return SpeakerRole.KerbalPilot;
    }

    private async Task<SubtitleItem?> ExecuteEventCoreAsync(FlightEventRequest request, CancellationToken ct)
    {
        TelemetrySnapshot telemetry = request.TelemetrySnapshot ?? new TelemetrySnapshot();
        CommNetState commNet = GetEffectiveCommNetState(telemetry);

        if (commNet == CommNetState.NoSignal &&
            request.EventType is FlightEventType.IdleChatter or FlightEventType.ProbeTelemetry)
        {
            return null;
        }

        long rot = Interlocked.Increment(ref _speakerRotation) - 1;
        (SpeakerRole speakerRole, string speakerName, bool isProbePing) = ResolveSpeaker(request.EventType, telemetry, rot);
        DisplayLanguage activeLang = ActiveLanguage;
        long id = Interlocked.Increment(ref _nextSubtitleId);
        int seed = unchecked(_options.Seed + (int)id * 7919);

        string textDe;
        string textEn;
        string spanishText;
        float[] processedSamples;

        if (commNet == CommNetState.NoSignal)
        {
            textDe = $"[Kein Signal] {speakerName}: Funkverbindung unterbrochen.";
            textEn = $"[No Signal] {speakerName}: Radio link unavailable.";
            spanishText = string.Empty;
            processedSamples = Array.Empty<float>();
        }
        else if (commNet == CommNetState.PlasmaBlackout)
        {
            textDe = $"[Funkstille - Plasma-Blackout] {speakerName}: Ionisationsstörung.";
            textEn = $"[Signal Lost - Plasma Blackout] {speakerName}: Ionization static.";
            spanishText = string.Empty;
            processedSamples = isProbePing
                ? ProbePingSynthesizer.Synthesize(ProbeSignalKind.TelemetryPing, CommNetState.PlasmaBlackout, seed)
                : KerbaleseDsp.ProcessVoice(ReadOnlySpan<float>.Empty, KerbaleseDsp.SampleRate,
                    KerbaleseDspOptions.ForSpeaker(speakerRole, speakerName, CommNetState.PlasmaBlackout, seed));
        }
        else if (isProbePing)
        {
            bool isSstv = request.EventType == FlightEventType.ScienceTransmission;
            ProbeSignalKind kind = isSstv ? ProbeSignalKind.SstvPreamble : ProbeSignalKind.TelemetryPing;
            string body = string.IsNullOrWhiteSpace(telemetry.BodyName) ? "Kerbin" : telemetry.BodyName.Trim();

            textDe = isSstv
                ? $"Sonde {speakerName}: SSTV-Wissenschaftspaket von {body} empfangen."
                : FormattableString.Invariant($"Sonde {speakerName}: Telemetrie-Ping von {body} ({telemetry.AltitudeM / 1000.0:F0} km).");
            textEn = isSstv
                ? $"Probe {speakerName}: SSTV science packet received from {body}."
                : FormattableString.Invariant($"Probe {speakerName}: Telemetry ping from {body} ({telemetry.AltitudeM / 1000.0:F0} km).");
            spanishText = string.Empty;
            processedSamples = ProbePingSynthesizer.Synthesize(kind, commNet, seed);
        }
        else
        {
            LlmChatterResult llmResult = await _llm.GenerateChatterAsync(
                request.EventType,
                telemetry,
                speakerRole,
                speakerName,
                request.Details,
                activeLang,
                ct).ConfigureAwait(false);

            textDe = llmResult.TextDe;
            textEn = llmResult.TextEn;
            spanishText = llmResult.SpanishText;

            TtsSynthesisResult ttsResult = await _tts.SynthesizeAsync(
                spanishText,
                speakerRole,
                speakerName,
                ct).ConfigureAwait(false);

            KerbaleseDspOptions dspOpts = KerbaleseDspOptions.ForSpeaker(
                speakerRole,
                speakerName,
                commNet,
                seed);

            processedSamples = KerbaleseDsp.ProcessVoice(
                ttsResult.Samples44100Hz,
                ttsResult.SampleRate,
                dspOpts);
        }

        string audioDeviceUsed = commNet == CommNetState.NoSignal
            ? "Silent (NoSignal)"
            : _audioPlayback.ActiveBackendName;

        if (processedSamples.Length > 0 && !string.IsNullOrWhiteSpace(_options.WavOutDir))
        {
            float gain;
            lock (_stateLock)
            {
                gain = Math.Clamp(_masterVolume * _voiceVolume, 0f, 1f);
            }

            float[] wavSamples = new float[processedSamples.Length];
            for (int i = 0; i < processedSamples.Length; i++)
            {
                wavSamples[i] = processedSamples[i] * gain;
            }

            try
            {
                string fileName = $"{id:D6}_{request.EventType}_{speakerRole}.wav";
                string wavPath = Path.Combine(Path.GetFullPath(_options.WavOutDir), fileName);
                WavWriter.WriteToFile(wavPath, wavSamples, KerbaleseDsp.SampleRate, 1);
            }
            catch (Exception ex)
            {
                _log($"[Director] Warning: Failed to export WAV to '{_options.WavOutDir}': {ex.Message}");
            }
        }

        double durationSec = processedSamples.Length / (double)KerbaleseDsp.SampleRate;
        var item = new SubtitleItem
        {
            Id = id,
            TimestampUtc = DateTime.UtcNow,
            Speaker = speakerName,
            SpeakerRole = speakerRole,
            DisplayLanguage = activeLang,
            TextDe = textDe,
            TextEn = textEn,
            TextDisplay = activeLang == DisplayLanguage.De ? textDe : textEn,
            SpanishText = spanishText,
            EventType = request.EventType,
            CommNetState = commNet,
            DurationSec = Math.Round(durationSec, 3),
            IsProbePing = isProbePing,
            AudioDeviceUsed = audioDeviceUsed
        };

        lock (_stateLock)
        {
            _lastTransmissionUtc = item.TimestampUtc;
            _nextIdleAllowedUtc = ComputeNextIdleTimeUtc(_lastTransmissionUtc, _chatterFrequencySeconds, (int)(id + _options.Seed));
            _history.Add(item);
            int maxHist = Math.Max(1, _options.MaxHistoryItems);
            if (_history.Count > maxHist)
            {
                _history.RemoveRange(0, _history.Count - maxHist);
            }
        }

        Interlocked.Increment(ref _totalTransmissions);

        if (processedSamples.Length > 0)
        {
            string tag = $"{id:D6}:{request.EventType}:{speakerRole}";
            try
            {
                _audioPlayback.EnqueueFireAndForget(processedSamples, KerbaleseDsp.SampleRate, 1, tag, _shutdownCts.Token);
            }
            catch (ObjectDisposedException)
            {
                // Ignore if playback service is already shutting down.
            }
        }

        return ProjectLanguageCopy(item, activeLang);
    }

    private async Task ProcessQueueLoopAsync()
    {
        try
        {
            while (!_shutdownCts.IsCancellationRequested)
            {
                await _queueSignal.WaitAsync(_shutdownCts.Token).ConfigureAwait(false);

                QueuedEvent? next = null;
                lock (_stateLock)
                {
                    if (_queue.Count > 0)
                    {
                        next = _queue.Dequeue();
                    }
                }

                if (next == null)
                {
                    continue;
                }

                await _processLock.WaitAsync(_shutdownCts.Token).ConfigureAwait(false);
                try
                {
                    await ExecuteEventCoreAsync(next.Request, _shutdownCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _log($"[Director] Error processing queued event {next.Request.EventType}: {ex.Message}");
                }
                finally
                {
                    _processLock.Release();
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
    }

    private async Task IdleSchedulerLoopAsync()
    {
        try
        {
            while (!_shutdownCts.IsCancellationRequested)
            {
                await Task.Delay(500, _shutdownCts.Token).ConfigureAwait(false);

                FlightEventRequest? idleRequest = null;
                DateTime now = DateTime.UtcNow;

                lock (_stateLock)
                {
                    if (_disposed || !_idleChatterEnabled)
                    {
                        continue;
                    }

                    TelemetrySnapshot snap = _latestTelemetry;
                    if (!snap.InFlight || snap.IsPaused)
                    {
                        continue;
                    }

                    if (string.Equals(snap.Situation, "PRELAUNCH", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(snap.Situation, "RECOVERED", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    CommNetState commNet = GetEffectiveCommNetState(snap);
                    if (commNet == CommNetState.NoSignal)
                    {
                        continue;
                    }

                    if (_queue.Count > 0 || now < _nextIdleAllowedUtc)
                    {
                        continue;
                    }

                    FlightEventType evt = snap.IsManned ? FlightEventType.IdleChatter : FlightEventType.ProbeTelemetry;
                    idleRequest = new FlightEventRequest
                    {
                        EventType = evt,
                        TelemetrySnapshot = CloneTelemetry(snap),
                        Details = "Periodic background chatter"
                    };

                    _nextIdleAllowedUtc = ComputeNextIdleTimeUtc(now, _chatterFrequencySeconds, (int)(_nextSubtitleId + _options.Seed + 1));
                }

                if (idleRequest != null)
                {
                    EnqueueEvent(idleRequest);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
    }

    private bool IsInCooldownLocked(FlightEventType eventType, DateTime nowUtc)
    {
        if (eventType == FlightEventType.ManualTest)
        {
            return false;
        }

        if (!_lastAcceptedUtc.TryGetValue(eventType, out DateTime prev))
        {
            return false;
        }

        double cooldownSec = eventType is FlightEventType.LowFuel or FlightEventType.HardReentry
            ? _options.AlertCooldownSeconds
            : _options.EventCooldownSeconds;

        return (nowUtc - prev).TotalSeconds < cooldownSec;
    }

    private bool TryDropLowestPriorityIfLowerLocked(int incomingPriority)
    {
        if (_queue.Count == 0)
        {
            return false;
        }

        var items = new List<QueuedEvent>(_queue.Count);
        while (_queue.Count > 0)
        {
            items.Add(_queue.Dequeue());
        }

        int dropIdx = 0;
        for (int i = 1; i < items.Count; i++)
        {
            if (items[i].Priority < items[dropIdx].Priority ||
                (items[i].Priority == items[dropIdx].Priority && items[i].Sequence < items[dropIdx].Sequence))
            {
                dropIdx = i;
            }
        }

        if (items[dropIdx].Priority >= incomingPriority)
        {
            foreach (QueuedEvent item in items)
            {
                _queue.Enqueue(item, (-item.Priority, item.Sequence));
            }
            return false;
        }

        items.RemoveAt(dropIdx);
        foreach (QueuedEvent remaining in items)
        {
            _queue.Enqueue(remaining, (-remaining.Priority, remaining.Sequence));
        }
        return true;
    }

    private void SyncAmbienceState()
    {
        bool ambienceActive;
        string? wavOutDir = _options.WavOutDir;

        lock (_stateLock)
        {
            if (_disposed)
            {
                return;
            }

            CommNetState commNet = GetEffectiveCommNetState(_latestTelemetry);
            ambienceActive = _ambienceEnabled &&
                             _latestTelemetry.InFlight &&
                             !_latestTelemetry.IsPaused &&
                             commNet != CommNetState.NoSignal;
        }

        _audioPlayback.SetAmbienceActive(ambienceActive);

        if (ambienceActive && !string.IsNullOrWhiteSpace(wavOutDir))
        {
            float gain = _audioPlayback.AmbienceEffectiveGain;
            if (gain > 0f)
            {
                lock (_ambienceFileLock)
                {
                    if (!_ambienceWavExported || Math.Abs(_lastExportedAmbienceGain - gain) > 0.05f)
                    {
                        try
                        {
                            float[] bedSamples = _audioPlayback.CaptureAmbienceWindow(2.0);
                            string ambPath = Path.Combine(Path.GetFullPath(wavOutDir), "ambience", "ambience_bed.wav");
                            WavWriter.WriteToFile(ambPath, bedSamples, KerbaleseDsp.SampleRate, 1);
                            _ambienceWavExported = true;
                            _lastExportedAmbienceGain = gain;
                        }
                        catch (Exception ex)
                        {
                            _log($"[Director] Warning: Failed to export ambience WAV: {ex.Message}");
                        }
                    }
                }
            }
        }
    }

    private static CommNetState GetEffectiveCommNetState(TelemetrySnapshot telemetry)
    {
        return telemetry.InPlasma ? CommNetState.PlasmaBlackout : telemetry.CommNetState;
    }

    private static double ClampChatterFrequency(double seconds)
    {
        return double.IsFinite(seconds) ? Math.Clamp(seconds, 2.0, 300.0) : 28.0;
    }

    private static DateTime ComputeNextIdleTimeUtc(DateTime fromUtc, double freqSeconds, int seed)
    {
        double clamped = ClampChatterFrequency(freqSeconds);
        // Deterministic slight jitter in [0.85, 1.05] so configured cadence stays responsive without robotic exactness.
        int bucket = Math.Abs(seed % 21);
        double factor = 0.85 + (bucket * 0.01);
        return fromUtc.AddSeconds(clamped * factor);
    }

    private static SubtitleItem ProjectLanguageCopy(SubtitleItem src, DisplayLanguage lang)
    {
        return new SubtitleItem
        {
            Id = src.Id,
            TimestampUtc = src.TimestampUtc,
            Speaker = src.Speaker,
            SpeakerRole = src.SpeakerRole,
            DisplayLanguage = lang,
            TextDe = src.TextDe,
            TextEn = src.TextEn,
            TextDisplay = lang == DisplayLanguage.De ? src.TextDe : src.TextEn,
            SpanishText = src.SpanishText,
            EventType = src.EventType,
            CommNetState = src.CommNetState,
            DurationSec = src.DurationSec,
            IsProbePing = src.IsProbePing,
            AudioDeviceUsed = src.AudioDeviceUsed
        };
    }

    private static TelemetrySnapshot CloneTelemetry(TelemetrySnapshot s)
    {
        return new TelemetrySnapshot
        {
            VesselName = s.VesselName ?? string.Empty,
            BodyName = s.BodyName ?? "Kerbin",
            Situation = s.Situation ?? "PRELAUNCH",
            AltitudeM = s.AltitudeM,
            SpeedMps = s.SpeedMps,
            OrbitalSpeedMps = s.OrbitalSpeedMps,
            GeeForce = s.GeeForce,
            DynamicPressureKpa = s.DynamicPressureKpa,
            FuelFraction = s.FuelFraction,
            IsManned = s.IsManned,
            CrewNames = s.CrewNames != null ? new List<string>(s.CrewNames) : new List<string>(),
            CommNetState = s.CommNetState,
            SignalStrength = s.SignalStrength,
            InPlasma = s.InPlasma,
            MasterVolume = s.MasterVolume,
            VoiceVolume = s.VoiceVolume,
            IsPaused = s.IsPaused,
            InFlight = s.InFlight,
            TimestampUtc = s.TimestampUtc
        };
    }

    private static FlightEventRequest CloneRequest(FlightEventRequest r)
    {
        return new FlightEventRequest
        {
            EventType = r.EventType,
            TelemetrySnapshot = CloneTelemetry(r.TelemetrySnapshot ?? new TelemetrySnapshot()),
            Details = r.Details ?? string.Empty
        };
    }

    public void Dispose()
    {
        DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    public async ValueTask DisposeAsync()
    {
        Task? drainTask = null;
        lock (_stateLock)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            if (_activeProcessCalls > 0)
            {
                _processDrainTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                drainTask = _processDrainTcs.Task;
            }
        }

        _shutdownCts.Cancel();
        try
        {
            await _workerTask.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        }
        catch
        {
            // Bounded wait on shutdown.
        }

        if (_schedulerTask != null)
        {
            try
            {
                await _schedulerTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch
            {
                // Bounded wait on shutdown.
            }
        }

        if (drainTask != null)
        {
            try
            {
                await drainTask.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            }
            catch
            {
                // Bounded wait on shutdown.
            }
        }

        bool allDrained;
        lock (_stateLock)
        {
            allDrained = _activeProcessCalls == 0;
        }

        if (allDrained && _workerTask.IsCompleted && (_schedulerTask == null || _schedulerTask.IsCompleted))
        {
            _queueSignal.Dispose();
            _processLock.Dispose();
            _shutdownCts.Dispose();
        }
    }
}
