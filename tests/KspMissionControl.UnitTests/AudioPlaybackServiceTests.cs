using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using KspMissionControl.Companion.Audio;
using Xunit;

namespace KspMissionControl.UnitTests;

public sealed class AudioPlaybackServiceTests
{
    private static AudioPlaybackService CreateHeadless(int maxQueueDepth = 16) =>
        new(new AudioPlaybackOptions
        {
            NoAudioDevice = true,
            PreferredBackend = AudioBackend.Headless,
            MaxQueueDepth = maxQueueDepth,
            SimulateRealtimeDelayInHeadless = false
        });

    [Fact]
    public async Task HeadlessInit_SucceedsAndReportsHeadlessBackend()
    {
        await using var service = CreateHeadless();
        Assert.Equal("Headless", service.ActiveBackendName);
        Assert.True(service.IsHeadless);
        Assert.Equal(0, service.PlayedCount);
        Assert.Empty(service.PlayedHistory);
    }

    [Fact]
    public async Task EnqueueAsync_ExecutesClipsInStrictFifoOrder()
    {
        await using var service = CreateHeadless();
        float[] clip = AudioTestHelpers.GenerateSine(1000.0, 0.05, amplitude: 0.4f);

        var t1 = service.EnqueueAsync(clip, tag: "clip-1");
        var t2 = service.EnqueueAsync(clip, tag: "clip-2");
        var t3 = service.EnqueueAsync(clip, tag: "clip-3");

        PlayedAudioRecord?[] results = await Task.WhenAll(t1, t2, t3);
        Assert.All(results, r => Assert.NotNull(r));

        var tags = service.PlayedHistory.Select(h => h.Tag).ToArray();
        Assert.Equal(new[] { "clip-1", "clip-2", "clip-3" }, tags);
    }

    [Fact]
    public async Task VolumeScaling_AndMute_ScaleRmsAndPeakDeterministically()
    {
        await using var service = CreateHeadless();
        float[] clip = AudioTestHelpers.GenerateSine(1000.0, 0.10, amplitude: 0.8f);

        service.SetVolumes(masterVolume: 1.0f, voiceVolume: 1.0f);
        PlayedAudioRecord? full = await service.EnqueueAsync(clip, tag: "full");
        Assert.NotNull(full);

        service.SetVolumes(masterVolume: 0.5f, voiceVolume: 0.4f); // 0.2x gain
        PlayedAudioRecord? scaled = await service.EnqueueAsync(clip, tag: "scaled");
        Assert.NotNull(scaled);
        Assert.InRange(scaled!.EffectiveGain, 0.199f, 0.201f);
        Assert.InRange(Math.Abs(scaled.MeasuredPeak - full!.MeasuredPeak * 0.2f), 0f, 1e-3f);
        Assert.InRange(Math.Abs(scaled.MeasuredRms - full.MeasuredRms * 0.2f), 0f, 1e-3f);

        service.SetMuted(true);
        Assert.Equal(0f, service.EffectiveGain);
        PlayedAudioRecord? muted = await service.EnqueueAsync(clip, tag: "muted");
        Assert.NotNull(muted);
        Assert.Equal(0f, muted!.MeasuredPeak);
        Assert.Equal(0f, muted.MeasuredRms);
    }

    [Fact]
    public async Task PauseAndResume_GatesPlaybackCompletion()
    {
        await using var service = CreateHeadless();
        float[] clip = AudioTestHelpers.GenerateSine(800.0, 0.05, amplitude: 0.5f);

        service.SetPaused(true);
        Assert.True(service.IsPaused);
        Assert.Equal(0f, service.EffectiveGain);

        Task<PlayedAudioRecord?> pausedTask = service.EnqueueAsync(clip, tag: "paused-clip");
        await Task.Delay(60);
        Assert.False(pausedTask.IsCompleted);

        service.SetPaused(false);
        PlayedAudioRecord? record = await pausedTask.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.NotNull(record);
        Assert.Equal("paused-clip", record!.Tag);
    }

    [Fact]
    public async Task BoundedQueueOverflow_AndDisposeAsync_ExitCleanlyWithoutDeadlock()
    {
        var service = CreateHeadless(maxQueueDepth: 2);
        float[] clip = AudioTestHelpers.GenerateSine(1000.0, 0.05, amplitude: 0.5f);

        service.SetPaused(true);
        var tasks = Enumerable.Range(1, 5)
            .Select(i => service.EnqueueAsync(clip, tag: $"overflow-{i}"))
            .ToArray();

        await Task.Delay(50);

        var sw = Stopwatch.StartNew();
        await service.DisposeAsync();
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(1.5), $"DisposeAsync took too long: {sw.Elapsed}");
        Assert.All(tasks, t => Assert.True(t.IsCompleted));
        Assert.Contains(tasks, t => t.IsCanceled);
    }

    [Fact]
    public async Task EnqueueAsync_PreCanceledAndLongLivedTokens_AndPostDisposeSetPaused_AreSafe()
    {
        var service = CreateHeadless(maxQueueDepth: 32);
        float[] clip = AudioTestHelpers.GenerateSine(1000.0, 0.01, amplitude: 0.4f);

        using var preCanceledCts = new CancellationTokenSource();
        preCanceledCts.Cancel();
        Task<PlayedAudioRecord?> preCanceledTask = service.EnqueueAsync(clip, tag: "pre-canceled", cancellationToken: preCanceledCts.Token);
        Assert.True(preCanceledTask.IsCanceled);

        // Long-lived token reused across many clips should complete cleanly and dispose registrations
        using var longLivedCts = new CancellationTokenSource();
        var tasks = Enumerable.Range(0, 25)
            .Select(i => service.EnqueueAsync(clip, tag: $"long-{i}", cancellationToken: longLivedCts.Token))
            .ToArray();

        PlayedAudioRecord?[] completed = await Task.WhenAll(tasks);
        Assert.All(completed, r => Assert.NotNull(r));
        longLivedCts.Cancel();

        await service.DisposeAsync();

        // Post-dispose SetPaused must be a safe no-op
        service.SetPaused(true);
        service.SetPaused(false);
        Assert.False(service.IsPaused);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => service.EnqueueAsync(clip));
    }

    [Fact]
    public async Task ConcurrentDisposeAsync_AndFlushAndStopAsync_DoNotThrowOrHang()
    {
        float[] clip = AudioTestHelpers.GenerateSine(900.0, 0.05, amplitude: 0.4f);
        const int iterations = 150;

        for (int i = 0; i < iterations; i++)
        {
            var service = CreateHeadless(maxQueueDepth: 8);
            if ((i & 1) == 1)
            {
                service.SetPaused(true);
            }

            Task<PlayedAudioRecord?>[] queuedTasks =
            {
                service.EnqueueAsync(clip, tag: "q1"),
                service.EnqueueAsync(clip, tag: "q2"),
                service.EnqueueAsync(clip, tag: "q3"),
                service.EnqueueAsync(clip, tag: "q4")
            };

            using var gate = new ManualResetEventSlim(false);
            Task dispose1 = Task.Run(async () =>
            {
                gate.Wait();
                await service.DisposeAsync();
            });
            Task flush = Task.Run(async () =>
            {
                gate.Wait();
                await service.FlushAndStopAsync();
            });
            Task dispose2 = Task.Run(async () =>
            {
                gate.Wait();
                await service.DisposeAsync();
            });

            gate.Set();

            await Task.WhenAll(dispose1, flush, dispose2).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(0, service.QueuedCount);
            Assert.All(queuedTasks, t => Assert.True(t.IsCompleted));
        }
    }

    [Fact]
    public async Task SetVolumes_NonFiniteValues_PreserveFiniteClampedState()
    {
        await using var service = CreateHeadless();
        service.SetVolumes(0.6f, 0.4f);
        service.SetVolumes(float.NaN, float.PositiveInfinity);

        Assert.True(float.IsFinite(service.MasterVolume));
        Assert.True(float.IsFinite(service.VoiceVolume));
        Assert.True(float.IsFinite(service.EffectiveGain));
        Assert.InRange(service.MasterVolume, 0f, 1f);
        Assert.InRange(service.VoiceVolume, 0f, 1f);

        service.SetVolumes(float.NegativeInfinity, 2.5f);
        Assert.Equal(0.6f, service.MasterVolume);
        Assert.Equal(1.0f, service.VoiceVolume);
    }

    [Fact]
    public async Task EnqueueFireAndForget_ReturnsImmediatelyAndPlaysClipsInFifoOrder()
    {
        await using var service = new AudioPlaybackService(new AudioPlaybackOptions
        {
            NoAudioDevice = true,
            PreferredBackend = AudioBackend.Headless,
            SimulateRealtimeDelayInHeadless = true
        });
        float[] clip = AudioTestHelpers.GenerateSine(880.0, 0.25, amplitude: 0.4f);

        var sw = Stopwatch.StartNew();
        service.EnqueueFireAndForget(clip, tag: "ff-1");
        service.EnqueueFireAndForget(clip, tag: "ff-2");
        sw.Stop();

        Assert.True(sw.ElapsedMilliseconds < 150, $"EnqueueFireAndForget blocked for {sw.ElapsedMilliseconds} ms");
        await service.WaitForPlaybackIdleAsync(TimeSpan.FromSeconds(4));
        Assert.Equal(new[] { "ff-1", "ff-2" }, service.PlayedHistory.Select(h => h.Tag).ToArray());
    }

    [Fact]
    public async Task AmbienceLoop_RespectsActiveMutePauseAndMasterVolume()
    {
        await using var service = CreateHeadless();
        Assert.False(service.IsAmbiencePlaying);
        Assert.Equal(0L, service.AmbienceFramesGenerated);

        service.SetVolumes(masterVolume: 0.5f, voiceVolume: 0.0f);
        service.SetAmbienceActive(true);
        Assert.True(service.IsAmbiencePlaying);

        DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(2);
        while (DateTime.UtcNow < deadline && service.AmbienceFramesGenerated <= 0)
        {
            await Task.Delay(20);
        }
        Assert.True(service.AmbienceFramesGenerated > 0);

        float[] activeWindow = service.CaptureAmbienceWindow(1.0);
        Assert.True(AudioTestHelpers.ComputePeakAbs(activeWindow) > 0.001f);

        service.SetMuted(true);
        Assert.False(service.IsAmbiencePlaying);
        Assert.Equal(0f, service.AmbienceEffectiveGain);
        Assert.Equal(0f, AudioTestHelpers.ComputePeakAbs(service.CaptureAmbienceWindow(0.5)));

        service.SetMuted(false);
        service.SetPaused(true);
        Assert.False(service.IsAmbiencePlaying);

        service.SetPaused(false);
        service.SetVolumes(masterVolume: 0.0f, voiceVolume: 1.0f);
        Assert.False(service.IsAmbiencePlaying);
    }
}
