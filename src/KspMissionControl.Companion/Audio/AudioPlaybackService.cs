using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace KspMissionControl.Companion.Audio;

public enum AudioBackend
{
    Auto = 0,
    Wasapi = 1,
    WaveOut = 2,
    Headless = 3
}

public sealed class AudioPlaybackOptions
{
    public bool NoAudioDevice { get; init; }
    public AudioBackend PreferredBackend { get; init; } = AudioBackend.Auto;
    public int MaxQueueDepth { get; init; } = 16;
    public bool SimulateRealtimeDelayInHeadless { get; init; }
}

public sealed record PlayedAudioRecord(
    string? Tag,
    int SampleCount,
    int SampleRate,
    int Channels,
    float EffectiveGain,
    float MeasuredRms,
    float MeasuredPeak,
    string BackendUsed);

public sealed class AudioPlaybackService : IAsyncDisposable, IDisposable
{
    private sealed class PlaybackItem
    {
        public PlaybackItem(float[] samples, int sampleRate, int channels, string? tag, CancellationToken callerToken)
        {
            Samples = samples;
            SampleRate = sampleRate;
            Channels = channels;
            Tag = tag;
            CallerToken = callerToken;
            Tcs = new TaskCompletionSource<PlayedAudioRecord?>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public float[] Samples { get; }
        public int SampleRate { get; }
        public int Channels { get; }
        public string? Tag { get; }
        public CancellationToken CallerToken { get; }
        public TaskCompletionSource<PlayedAudioRecord?> Tcs { get; }
        public CancellationTokenRegistration TokenRegistration { get; set; }

        public void DisposeRegistration()
        {
            TokenRegistration.Dispose();
        }
    }

    private sealed class FloatArraySampleProvider : ISampleProvider
    {
        private readonly float[] _samples;
        private int _position;

        public FloatArraySampleProvider(float[] samples, int sampleRate, int channels)
        {
            _samples = samples;
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels);
        }

        public WaveFormat WaveFormat { get; }

        public int Read(float[] buffer, int offset, int count)
        {
            int available = _samples.Length - _position;
            if (available <= 0)
            {
                return 0;
            }

            int toCopy = Math.Min(available, count);
            Array.Copy(_samples, _position, buffer, offset, toCopy);
            _position += toCopy;
            return toCopy;
        }
    }

    private sealed class LoopingAmbienceSampleProvider : ISampleProvider
    {
        private readonly float[] _loop;
        private readonly Func<float> _getGain;
        private readonly Action<int> _onFramesRead;
        private int _position;

        public LoopingAmbienceSampleProvider(float[] loop, Func<float> getGain, Action<int> onFramesRead)
        {
            _loop = loop;
            _getGain = getGain;
            _onFramesRead = onFramesRead;
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(KerbaleseDsp.SampleRate, 1);
        }

        public WaveFormat WaveFormat { get; }

        public int Read(float[] buffer, int offset, int count)
        {
            float gain = _getGain();
            if (gain <= 0f || _loop.Length == 0)
            {
                Array.Clear(buffer, offset, count);
                return count;
            }

            int pos = _position;
            for (int i = 0; i < count; i++)
            {
                buffer[offset + i] = _loop[pos] * gain;
                pos++;
                if (pos >= _loop.Length)
                {
                    pos = 0;
                }
            }
            _position = pos;
            _onFramesRead(count);
            return count;
        }
    }

    private const float AmbienceMixScale = 0.5f;

    private readonly AudioPlaybackOptions _options;
    private readonly Channel<PlaybackItem> _queue;
    private readonly CancellationTokenSource _shutdownCts = new();
    private readonly Task _workerTask;
    private readonly SemaphoreSlim _ambienceSignal = new(0);
    private readonly Task _ambienceTask;
    private readonly object _stateLock = new();
    private readonly List<PlayedAudioRecord> _history = new();

    private TaskCompletionSource<bool> _resumeGate;
    private string _activeBackendName;
    private string _fallbackReason;
    private float _masterVolume = 1.0f;
    private float _voiceVolume = 1.0f;
    private bool _isPaused;
    private bool _isMuted;
    private bool _isPlaying;
    private int _queuedCount;
    private bool _disposed;
    private Task? _shutdownTask;
    private Task? _lastEnqueuedTask;
    private int _ctsDisposed;

    private IWavePlayer? _activePlayer;
    private VolumeSampleProvider? _activeVolumeProvider;

    private float[]? _ambienceLoop;
    private bool _ambienceActive;
    private long _ambienceFramesGenerated;
    private int _ambienceLoopPos;
    private float _ambienceLastRms;
    private IWavePlayer? _ambiencePlayer;
    private bool _ambienceHardwareFailed;

    public AudioPlaybackService(AudioPlaybackOptions? options = null)
    {
        _options = options ?? new AudioPlaybackOptions();
        _resumeGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _resumeGate.SetResult(true);

        (_activeBackendName, _fallbackReason) = ResolveBackend(_options);

        var channelOpts = new BoundedChannelOptions(Math.Max(1, _options.MaxQueueDepth))
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropOldest
        };

        _queue = Channel.CreateBounded<PlaybackItem>(channelOpts, dropped =>
        {
            Interlocked.Decrement(ref _queuedCount);
            dropped.DisposeRegistration();
            dropped.Tcs.TrySetCanceled();
        });

        _workerTask = Task.Run(ProcessQueueAsync);
        _ambienceTask = Task.Run(RunAmbienceLoopAsync);
    }

    public string ActiveBackendName
    {
        get { lock (_stateLock) return _activeBackendName; }
    }

    public string FallbackReason
    {
        get { lock (_stateLock) return _fallbackReason; }
    }

    public bool IsHeadless => ActiveBackendName == "Headless";

    public float MasterVolume
    {
        get { lock (_stateLock) return _masterVolume; }
    }

    public float VoiceVolume
    {
        get { lock (_stateLock) return _voiceVolume; }
    }

    public bool IsPaused
    {
        get { lock (_stateLock) return _isPaused; }
    }

    public bool IsMuted
    {
        get { lock (_stateLock) return _isMuted; }
    }

    public float EffectiveGain
    {
        get
        {
            lock (_stateLock)
            {
                return (_isPaused || _isMuted) ? 0f : _masterVolume * _voiceVolume;
            }
        }
    }

    public bool IsPlaying
    {
        get { lock (_stateLock) return _isPlaying; }
    }

    public int QueuedCount => Math.Max(0, Volatile.Read(ref _queuedCount));

    public int PlayedCount
    {
        get { lock (_stateLock) return _history.Count; }
    }

    public IReadOnlyList<PlayedAudioRecord> PlayedHistory
    {
        get
        {
            lock (_stateLock)
            {
                return _history.ToArray();
            }
        }
    }

    public bool AmbienceRequested
    {
        get { lock (_stateLock) return _ambienceActive; }
    }

    public bool IsAmbiencePlaying
    {
        get
        {
            lock (_stateLock)
            {
                return !_disposed && _ambienceActive && !_isPaused && !_isMuted && _masterVolume > 0f;
            }
        }
    }

    public float AmbienceEffectiveGain
    {
        get
        {
            lock (_stateLock)
            {
                return (!_disposed && _ambienceActive && !_isPaused && !_isMuted) ? _masterVolume * AmbienceMixScale : 0f;
            }
        }
    }

    public long AmbienceFramesGenerated => Interlocked.Read(ref _ambienceFramesGenerated);

    public float LastAmbienceMeasuredRms
    {
        get { lock (_stateLock) return _ambienceLastRms; }
    }

    public void SetAmbienceActive(bool active)
    {
        bool changed = false;
        lock (_stateLock)
        {
            if (_disposed)
            {
                return;
            }

            if (active && _ambienceLoop == null)
            {
                _ambienceLoop = AmbienceSynthesizer.SynthesizeCabinAmbience(8.0, seed: 777, targetRmsDbfs: -24.0);
            }

            if (_ambienceActive != active)
            {
                _ambienceActive = active;
                if (!active)
                {
                    _ambienceLastRms = 0f;
                }
                changed = true;
            }
        }

        if (changed)
        {
            TrySignalAmbience();
        }
    }

    public float[] CaptureAmbienceWindow(double durationSeconds = 2.0)
    {
        double clampedDur = double.IsFinite(durationSeconds) ? Math.Clamp(durationSeconds, 0.25, 8.0) : 2.0;
        int count = Math.Max(1, (int)Math.Round(clampedDur * KerbaleseDsp.SampleRate));

        float[]? loop;
        float gain;
        lock (_stateLock)
        {
            if (_disposed || !_ambienceActive || _isPaused || _isMuted || _masterVolume <= 0f)
            {
                return new float[count];
            }

            _ambienceLoop ??= AmbienceSynthesizer.SynthesizeCabinAmbience(8.0, seed: 777, targetRmsDbfs: -24.0);
            loop = _ambienceLoop;
            gain = _masterVolume * AmbienceMixScale;
        }

        float[] result = new float[count];
        for (int i = 0; i < count; i++)
        {
            result[i] = loop[i % loop.Length] * gain;
        }
        return result;
    }

    public void SetVolumes(float masterVolume, float voiceVolume)
    {
        lock (_stateLock)
        {
            if (float.IsFinite(masterVolume))
            {
                _masterVolume = Math.Clamp(masterVolume, 0f, 1f);
            }
            if (float.IsFinite(voiceVolume))
            {
                _voiceVolume = Math.Clamp(voiceVolume, 0f, 1f);
            }
            UpdateActiveVolumeLocked();
        }

        TrySignalAmbience();
    }

    public void SetPaused(bool paused)
    {
        IWavePlayer? playerToControl = null;
        bool shouldPause = false;
        bool shouldResume = false;

        lock (_stateLock)
        {
            if (_disposed || _isPaused == paused)
            {
                return;
            }

            _isPaused = paused;
            if (paused)
            {
                _resumeGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                shouldPause = true;
            }
            else
            {
                _resumeGate.TrySetResult(true);
                shouldResume = true;
            }

            UpdateActiveVolumeLocked();
            playerToControl = _activePlayer;
        }

        if (playerToControl != null)
        {
            try
            {
                if (shouldPause)
                {
                    playerToControl.Pause();
                }
                else if (shouldResume)
                {
                    playerToControl.Play();
                }
            }
            catch
            {
                // Ignore device errors during pause/resume state transitions.
            }
        }

        TrySignalAmbience();
    }

    public void SetMuted(bool muted)
    {
        lock (_stateLock)
        {
            _isMuted = muted;
            UpdateActiveVolumeLocked();
        }

        TrySignalAmbience();
    }

    public Task<PlayedAudioRecord?> EnqueueAsync(
        float[] samples,
        int sampleRate = 44100,
        int channels = 1,
        string? tag = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(samples);
        if (sampleRate < 8000 || sampleRate > 192000)
        {
            throw new ArgumentOutOfRangeException(nameof(sampleRate), sampleRate, "Sample rate must be between 8000 and 192000 Hz.");
        }
        if (channels != 1 && channels != 2)
        {
            throw new ArgumentOutOfRangeException(nameof(channels), channels, "Channels must be 1 or 2.");
        }
        if (channels == 2 && (samples.Length % 2) != 0)
        {
            throw new ArgumentException("Stereo sample buffer length must be even.", nameof(samples));
        }

        lock (_stateLock)
        {
            if (_disposed)
            {
                throw new ObjectDisposedException(nameof(AudioPlaybackService));
            }
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<PlayedAudioRecord?>(cancellationToken);
        }

        float[] copy = new float[samples.Length];
        Array.Copy(samples, copy, samples.Length);

        var item = new PlaybackItem(copy, sampleRate, channels, tag, cancellationToken);
        if (cancellationToken.CanBeCanceled)
        {
            item.TokenRegistration = cancellationToken.Register(
                static state =>
                {
                    var pi = (PlaybackItem)state!;
                    pi.Tcs.TrySetCanceled(pi.CallerToken);
                },
                item);
        }

        Interlocked.Increment(ref _queuedCount);
        if (!_queue.Writer.TryWrite(item))
        {
            Interlocked.Decrement(ref _queuedCount);
            item.DisposeRegistration();
            item.Tcs.TrySetCanceled();
        }
        else
        {
            lock (_stateLock)
            {
                _lastEnqueuedTask = item.Tcs.Task;
            }
        }

        return item.Tcs.Task;
    }

    public void EnqueueFireAndForget(
        float[] samples,
        int sampleRate = 44100,
        int channels = 1,
        string? tag = null,
        CancellationToken cancellationToken = default)
    {
        Task<PlayedAudioRecord?> task = EnqueueAsync(samples, sampleRate, channels, tag, cancellationToken);
        _ = task.ContinueWith(
            static t => _ = t.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    public async Task WaitForPlaybackIdleAsync(TimeSpan timeout, CancellationToken ct = default)
    {
        DateTime deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();

            Task? lastTask;
            bool idle;
            lock (_stateLock)
            {
                lastTask = _lastEnqueuedTask;
                idle = !_isPlaying && Volatile.Read(ref _queuedCount) <= 0 && (lastTask == null || lastTask.IsCompleted);
            }

            if (idle)
            {
                return;
            }

            if (lastTask != null && !lastTask.IsCompleted)
            {
                TimeSpan remaining = deadline - DateTime.UtcNow;
                if (remaining > TimeSpan.Zero)
                {
                    try
                    {
                        await lastTask.WaitAsync(remaining < TimeSpan.FromMilliseconds(50) ? remaining : TimeSpan.FromMilliseconds(50), ct).ConfigureAwait(false);
                    }
                    catch (TimeoutException)
                    {
                        // Continue polling until deadline.
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        // Queued item canceled independently.
                    }
                    catch when (!ct.IsCancellationRequested)
                    {
                        // Ignore item fault during idle wait.
                    }
                }
            }
            else
            {
                await Task.Delay(15, ct).ConfigureAwait(false);
            }
        }
    }

    public async Task FlushAndStopAsync()
    {
        Task shutdownTask;
        lock (_stateLock)
        {
            _disposed = true;
            _resumeGate.TrySetCanceled();
            _shutdownTask ??= FlushAndStopCoreAsync();
            shutdownTask = _shutdownTask;
        }

        await shutdownTask.ConfigureAwait(false);
    }

    private async Task FlushAndStopCoreAsync()
    {
        _queue.Writer.TryComplete();
        _shutdownCts.Cancel();
        TrySignalAmbience();

        IWavePlayer? player;
        IWavePlayer? ambPlayer;
        lock (_stateLock)
        {
            player = _activePlayer;
            ambPlayer = _ambiencePlayer;
        }
        if (player != null)
        {
            try { player.Stop(); } catch { }
        }
        if (ambPlayer != null)
        {
            try { ambPlayer.Stop(); } catch { }
        }

        while (_queue.Reader.TryRead(out PlaybackItem? remaining))
        {
            Interlocked.Decrement(ref _queuedCount);
            remaining.DisposeRegistration();
            remaining.Tcs.TrySetCanceled();
        }

        try
        {
            await _workerTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch
        {
            // Bounded wait on shutdown.
        }

        try
        {
            await _ambienceTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch
        {
            // Bounded wait on shutdown.
        }
    }

    public void Dispose()
    {
        DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    public async ValueTask DisposeAsync()
    {
        await FlushAndStopAsync().ConfigureAwait(false);
        if (Interlocked.Exchange(ref _ctsDisposed, 1) == 0)
        {
            _shutdownCts.Dispose();
            _ambienceSignal.Dispose();
        }
    }

    private void UpdateActiveVolumeLocked()
    {
        if (_activeVolumeProvider != null)
        {
            _activeVolumeProvider.Volume = (_isPaused || _isMuted) ? 0f : _masterVolume * _voiceVolume;
        }
    }

    private async Task WaitUntilUnpausedAsync(CancellationToken ct)
    {
        while (true)
        {
            Task<bool> gateTask;
            lock (_stateLock)
            {
                if (!_isPaused)
                {
                    return;
                }
                gateTask = _resumeGate.Task;
            }

            await gateTask.WaitAsync(ct).ConfigureAwait(false);
        }
    }

    private async Task ProcessQueueAsync()
    {
        try
        {
            await foreach (PlaybackItem item in _queue.Reader.ReadAllAsync(_shutdownCts.Token).ConfigureAwait(false))
            {
                Interlocked.Decrement(ref _queuedCount);

                if (item.CallerToken.IsCancellationRequested || _shutdownCts.IsCancellationRequested)
                {
                    item.DisposeRegistration();
                    item.Tcs.TrySetCanceled();
                    continue;
                }

                try
                {
                    using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(_shutdownCts.Token, item.CallerToken);
                    await WaitUntilUnpausedAsync(linkedCts.Token).ConfigureAwait(false);

                    lock (_stateLock)
                    {
                        _isPlaying = true;
                    }

                    PlayedAudioRecord record = await PlayItemAsync(item, linkedCts.Token).ConfigureAwait(false);

                    lock (_stateLock)
                    {
                        _history.Add(record);
                        _isPlaying = false;
                    }

                    item.Tcs.TrySetResult(record);
                }
                catch (OperationCanceledException)
                {
                    lock (_stateLock)
                    {
                        _isPlaying = false;
                    }
                    item.Tcs.TrySetCanceled();
                }
                catch (Exception ex)
                {
                    lock (_stateLock)
                    {
                        _isPlaying = false;
                    }
                    item.Tcs.TrySetException(ex);
                }
                finally
                {
                    item.DisposeRegistration();
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown
        }
    }

    private async Task<PlayedAudioRecord> PlayItemAsync(PlaybackItem item, CancellationToken ct)
    {
        string backend;
        lock (_stateLock)
        {
            backend = _activeBackendName;
        }

        if (backend == "WasapiOut")
        {
            try
            {
                return await PlayWasapiAsync(item, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                string nextBackend = IsWaveOutAvailable() ? "WaveOutEvent" : "Headless";
                lock (_stateLock)
                {
                    _fallbackReason = $"WasapiOut runtime fallback: {ex.Message}";
                    _activeBackendName = nextBackend;
                    backend = nextBackend;
                }
            }
        }

        if (backend == "WaveOutEvent")
        {
            try
            {
                return await PlayWaveOutAsync(item, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                lock (_stateLock)
                {
                    _fallbackReason = $"WaveOutEvent runtime fallback: {ex.Message}";
                    _activeBackendName = "Headless";
                }
            }
        }

        return await PlayHeadlessAsync(item, ct).ConfigureAwait(false);
    }

    private async Task<PlayedAudioRecord> PlayWasapiAsync(PlaybackItem item, CancellationToken ct)
    {
        using var enumerator = new MMDeviceEnumerator();
        using var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        WaveFormat mixFormat = device.AudioClient.MixFormat;

        ISampleProvider source = new FloatArraySampleProvider(item.Samples, item.SampleRate, item.Channels);
        if (item.Channels == 1 && mixFormat.Channels >= 2)
        {
            source = new MonoToStereoSampleProvider(source);
        }
        if (item.SampleRate != mixFormat.SampleRate)
        {
            source = new WdlResamplingSampleProvider(source, mixFormat.SampleRate);
        }

        float gainAtStart = EffectiveGain;
        var volumeProvider = new VolumeSampleProvider(source) { Volume = gainAtStart };

        using var player = new WasapiOut(device, AudioClientShareMode.Shared, useEventSync: true, latency: 100);
        await RunHardwarePlayerAsync(player, volumeProvider, item, ct).ConfigureAwait(false);

        (float rms, float peak) = MeasureScaledStats(item.Samples, gainAtStart);
        return new PlayedAudioRecord(
            item.Tag,
            item.Samples.Length,
            item.SampleRate,
            item.Channels,
            gainAtStart,
            rms,
            peak,
            "WasapiOut");
    }

    private async Task<PlayedAudioRecord> PlayWaveOutAsync(PlaybackItem item, CancellationToken ct)
    {
        ISampleProvider source = new FloatArraySampleProvider(item.Samples, item.SampleRate, item.Channels);
        float gainAtStart = EffectiveGain;
        var volumeProvider = new VolumeSampleProvider(source) { Volume = gainAtStart };

        using var player = new WaveOutEvent { DesiredLatency = 150 };
        await RunHardwarePlayerAsync(player, volumeProvider, item, ct).ConfigureAwait(false);

        (float rms, float peak) = MeasureScaledStats(item.Samples, gainAtStart);
        return new PlayedAudioRecord(
            item.Tag,
            item.Samples.Length,
            item.SampleRate,
            item.Channels,
            gainAtStart,
            rms,
            peak,
            "WaveOutEvent");
    }

    private async Task RunHardwarePlayerAsync(
        IWavePlayer player,
        VolumeSampleProvider volumeProvider,
        PlaybackItem item,
        CancellationToken ct)
    {
        var stoppedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnStopped(object? s, StoppedEventArgs e)
        {
            if (e.Exception != null)
            {
                stoppedTcs.TrySetException(e.Exception);
            }
            else
            {
                stoppedTcs.TrySetResult(true);
            }
        }

        player.PlaybackStopped += OnStopped;
        try
        {
            player.Init(volumeProvider);
            lock (_stateLock)
            {
                _activePlayer = player;
                _activeVolumeProvider = volumeProvider;
                UpdateActiveVolumeLocked();
            }

            if (!IsPaused)
            {
                player.Play();
            }

            using CancellationTokenRegistration reg = ct.Register(() =>
            {
                try { player.Stop(); } catch { }
                stoppedTcs.TrySetCanceled(ct);
            });

            await stoppedTcs.Task.ConfigureAwait(false);
        }
        finally
        {
            player.PlaybackStopped -= OnStopped;
            lock (_stateLock)
            {
                _activePlayer = null;
                _activeVolumeProvider = null;
            }
        }
    }

    private async Task<PlayedAudioRecord> PlayHeadlessAsync(PlaybackItem item, CancellationToken ct)
    {
        var source = new FloatArraySampleProvider(item.Samples, item.SampleRate, item.Channels);
        var volumeProvider = new VolumeSampleProvider(source);

        lock (_stateLock)
        {
            _activeVolumeProvider = volumeProvider;
            UpdateActiveVolumeLocked();
        }

        try
        {
            float[] chunk = new float[1024];
            double sumSq = 0.0;
            float peak = 0f;
            long totalRead = 0;

            while (true)
            {
                ct.ThrowIfCancellationRequested();
                await WaitUntilUnpausedAsync(ct).ConfigureAwait(false);

                lock (_stateLock)
                {
                    UpdateActiveVolumeLocked();
                }

                int read = volumeProvider.Read(chunk, 0, chunk.Length);
                if (read <= 0)
                {
                    break;
                }

                for (int i = 0; i < read; i++)
                {
                    float s = chunk[i];
                    sumSq += (double)s * s;
                    float abs = Math.Abs(s);
                    if (abs > peak)
                    {
                        peak = abs;
                    }
                }
                totalRead += read;

                if (_options.SimulateRealtimeDelayInHeadless)
                {
                    double chunkMs = (read / (double)item.Channels) * 1000.0 / item.SampleRate;
                    if (chunkMs >= 1.0)
                    {
                        await Task.Delay(TimeSpan.FromMilliseconds(chunkMs), ct).ConfigureAwait(false);
                    }
                }
            }

            float rms = totalRead > 0 ? (float)Math.Sqrt(sumSq / totalRead) : 0f;
            float gain = EffectiveGain;
            return new PlayedAudioRecord(
                item.Tag,
                item.Samples.Length,
                item.SampleRate,
                item.Channels,
                gain,
                rms,
                peak,
                "Headless");
        }
        finally
        {
            lock (_stateLock)
            {
                _activeVolumeProvider = null;
            }
        }
    }

    private static (float Rms, float Peak) MeasureScaledStats(float[] samples, float gain)
    {
        if (samples.Length == 0)
        {
            return (0f, 0f);
        }

        double sumSq = 0.0;
        float peak = 0f;
        for (int i = 0; i < samples.Length; i++)
        {
            float s = samples[i] * gain;
            sumSq += (double)s * s;
            float abs = Math.Abs(s);
            if (abs > peak)
            {
                peak = abs;
            }
        }

        return ((float)Math.Sqrt(sumSq / samples.Length), peak);
    }

    private static (string Backend, string FallbackReason) ResolveBackend(AudioPlaybackOptions options)
    {
        if (options.NoAudioDevice || options.PreferredBackend == AudioBackend.Headless)
        {
            return ("Headless", options.NoAudioDevice ? "NoAudioDevice option enabled." : "Headless backend requested.");
        }

        var reasons = new List<string>();

        if (options.PreferredBackend is AudioBackend.Auto or AudioBackend.Wasapi)
        {
            try
            {
                using var enumerator = new MMDeviceEnumerator();
                using var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                _ = device.AudioClient.MixFormat;
                return ("WasapiOut", string.Empty);
            }
            catch (Exception ex)
            {
                reasons.Add($"WASAPI unavailable: {ex.Message}");
                if (options.PreferredBackend == AudioBackend.Wasapi)
                {
                    return ("Headless", string.Join(" | ", reasons));
                }
            }
        }

        if (options.PreferredBackend is AudioBackend.Auto or AudioBackend.WaveOut)
        {
            try
            {
                if (IsWaveOutAvailable())
                {
                    return ("WaveOutEvent", string.Join(" | ", reasons));
                }
                reasons.Add("WaveOut unavailable: no render devices found.");
            }
            catch (Exception ex)
            {
                reasons.Add($"WaveOut unavailable: {ex.Message}");
            }
        }

        return ("Headless", reasons.Count > 0 ? string.Join(" | ", reasons) : "No audio backend available.");
    }

    private static bool IsWaveOutAvailable()
    {
        try
        {
            using var waveOut = new WaveOutEvent();
            waveOut.Init(new SilenceProvider(WaveFormat.CreateIeeeFloatWaveFormat(44100, 1)));
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void TrySignalAmbience()
    {
        try
        {
            if (Volatile.Read(ref _ctsDisposed) == 0 && _ambienceSignal.CurrentCount == 0)
            {
                _ambienceSignal.Release();
            }
        }
        catch
        {
            // Ignore disposal race during shutdown.
        }
    }

    private async Task RunAmbienceLoopAsync()
    {
        IWavePlayer? hwPlayer = null;
        try
        {
            while (!_shutdownCts.IsCancellationRequested)
            {
                bool shouldPlay;
                string backend;
                float gain;
                float[]? loop;
                bool hwFailed;

                lock (_stateLock)
                {
                    shouldPlay = !_disposed && _ambienceActive && !_isPaused && !_isMuted && _masterVolume > 0f;
                    backend = _activeBackendName;
                    gain = shouldPlay ? _masterVolume * AmbienceMixScale : 0f;
                    loop = _ambienceLoop;
                    hwFailed = _ambienceHardwareFailed;
                }

                if (!shouldPlay || loop == null || loop.Length == 0)
                {
                    if (hwPlayer != null)
                    {
                        StopAndDisposeAmbiencePlayer(ref hwPlayer);
                    }

                    lock (_stateLock)
                    {
                        _ambienceLastRms = 0f;
                    }

                    await _ambienceSignal.WaitAsync(_shutdownCts.Token).ConfigureAwait(false);
                    continue;
                }

                if (!hwFailed && backend is "WasapiOut" or "WaveOutEvent")
                {
                    if (hwPlayer == null)
                    {
                        hwPlayer = TryStartHardwareAmbiencePlayer(backend, loop);
                        if (hwPlayer == null)
                        {
                            lock (_stateLock)
                            {
                                _ambienceHardwareFailed = true;
                            }
                        }
                    }

                    if (hwPlayer != null)
                    {
                        lock (_stateLock)
                        {
                            _ambienceLastRms = 0.063f * gain; // ~ -24 dBFS loop * gain
                        }
                        await Task.Delay(100, _shutdownCts.Token).ConfigureAwait(false);
                        continue;
                    }
                }

                // Headless (or hardware fallback) deterministic chunk pump (~50 ms per chunk)
                const int chunkLen = 2205;
                double sumSq = 0.0;
                int pos = _ambienceLoopPos;
                for (int i = 0; i < chunkLen; i++)
                {
                    float s = loop[pos] * gain;
                    sumSq += (double)s * s;
                    pos++;
                    if (pos >= loop.Length)
                    {
                        pos = 0;
                    }
                }
                _ambienceLoopPos = pos;

                float rms = (float)Math.Sqrt(sumSq / chunkLen);
                lock (_stateLock)
                {
                    _ambienceLastRms = rms;
                }
                Interlocked.Add(ref _ambienceFramesGenerated, chunkLen);

                await Task.Delay(50, _shutdownCts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
        finally
        {
            if (hwPlayer != null)
            {
                StopAndDisposeAmbiencePlayer(ref hwPlayer);
            }
        }
    }

    private IWavePlayer? TryStartHardwareAmbiencePlayer(string backend, float[] loop)
    {
        try
        {
            var provider = new LoopingAmbienceSampleProvider(
                loop,
                () => AmbienceEffectiveGain,
                n => Interlocked.Add(ref _ambienceFramesGenerated, n));

            if (backend == "WasapiOut")
            {
                using var enumerator = new MMDeviceEnumerator();
                using var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                WaveFormat mixFormat = device.AudioClient.MixFormat;

                ISampleProvider source = provider;
                if (mixFormat.Channels >= 2)
                {
                    source = new MonoToStereoSampleProvider(source);
                }
                if (mixFormat.SampleRate != KerbaleseDsp.SampleRate)
                {
                    source = new WdlResamplingSampleProvider(source, mixFormat.SampleRate);
                }

                var player = new WasapiOut(device, AudioClientShareMode.Shared, useEventSync: true, latency: 120);
                player.Init(source);
                lock (_stateLock)
                {
                    _ambiencePlayer = player;
                }
                player.Play();
                return player;
            }
            else
            {
                var player = new WaveOutEvent { DesiredLatency = 160 };
                player.Init(provider);
                lock (_stateLock)
                {
                    _ambiencePlayer = player;
                }
                player.Play();
                return player;
            }
        }
        catch
        {
            lock (_stateLock)
            {
                _ambiencePlayer = null;
            }
            return null;
        }
    }

    private void StopAndDisposeAmbiencePlayer(ref IWavePlayer? player)
    {
        if (player == null)
        {
            return;
        }

        lock (_stateLock)
        {
            if (ReferenceEquals(_ambiencePlayer, player))
            {
                _ambiencePlayer = null;
            }
        }

        try { player.Stop(); } catch { }
        try { player.Dispose(); } catch { }
        player = null;
    }
}
