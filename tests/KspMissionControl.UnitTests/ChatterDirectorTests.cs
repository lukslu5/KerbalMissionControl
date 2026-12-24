using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using KspMissionControl.Companion.Audio;
using KspMissionControl.Companion.Inference;
using KspMissionControl.Contracts;
using Xunit;

namespace KspMissionControl.UnitTests;

public sealed class ChatterDirectorTests : IDisposable
{
    private readonly string _tempRoot;

    public ChatterDirectorTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "kmc_director_tests_" + Guid.NewGuid().ToString("N"));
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
            // Ignore temp cleanup.
        }
    }

    [Fact]
    public async Task All24ActiveFlightEvents_ExecuteCleanlyAndExportWav()
    {
        string wavDir = Path.Combine(_tempRoot, "wav_all24");
        using var playback = new AudioPlaybackService(new AudioPlaybackOptions { NoAudioDevice = true });
        await using var director = new ChatterDirector(
            new FakeLlmGenerator(),
            new FakeTtsSynthesizer(),
            playback,
            new ChatterDirectorOptions(WavOutDir: wavDir, EnablePeriodicScheduler: false));

        var snap = new TelemetrySnapshot
        {
            VesselName = "Mun Odyssey",
            BodyName = "Kerbin",
            Situation = "FLYING",
            AltitudeM = 12000,
            SpeedMps = 650,
            GeeForce = 2.1,
            IsManned = true,
            CrewNames = ["Jebediah Kerman", "Bill Kerman", "Bob Kerman"],
            CommNetState = CommNetState.Green,
            InFlight = true
        };

        SubtitleItem? noneRes = await director.ProcessEventNowAsync(new FlightEventRequest
        {
            EventType = FlightEventType.None,
            TelemetrySnapshot = snap
        });
        Assert.Null(noneRes);

        int count = 0;
        foreach (FlightEventType evt in Enum.GetValues<FlightEventType>())
        {
            if (evt == FlightEventType.None)
            {
                continue;
            }

            count++;
            SubtitleItem? sub = await director.ProcessEventNowAsync(new FlightEventRequest
            {
                EventType = evt,
                TelemetrySnapshot = snap,
                Details = $"Test {evt}"
            });

            Assert.NotNull(sub);
            Assert.Equal(evt, sub!.EventType);
            Assert.False(string.IsNullOrWhiteSpace(sub.TextDe));
            Assert.False(string.IsNullOrWhiteSpace(sub.TextEn));
            Assert.False(string.IsNullOrWhiteSpace(sub.SpanishText));
            Assert.True(sub.DurationSec > 0.2);
        }

        Assert.Equal(24, count);
        string[] wavs = Directory.GetFiles(wavDir, "*.wav");
        Assert.Equal(24, wavs.Length);

        WavData firstWav = WavWriter.ReadFromFile(wavs[0]);
        Assert.Equal(KerbaleseDsp.SampleRate, firstWav.SampleRate);
        Assert.Equal(1, firstWav.Channels);
        Assert.True(firstWav.Samples.Length > 8000);
    }

    [Fact]
    public async Task MannedLaunchAndOrbitAchieved_RouteToKerbalCrew_WhileProbeNeverUsesKerbals()
    {
        using var playback = new AudioPlaybackService(new AudioPlaybackOptions { NoAudioDevice = true });
        await using var director = new ChatterDirector(
            new FakeLlmGenerator(),
            new FakeTtsSynthesizer(),
            playback,
            new ChatterDirectorOptions(EnablePeriodicScheduler: false));

        var jebSnap = new TelemetrySnapshot
        {
            VesselName = "Kerbal X",
            IsManned = true,
            CrewNames = ["Jebediah Kerman"],
            CommNetState = CommNetState.Green
        };

        SubtitleItem? launchSub = await director.ProcessEventNowAsync(new FlightEventRequest
        {
            EventType = FlightEventType.Launch,
            TelemetrySnapshot = jebSnap
        });
        Assert.NotNull(launchSub);
        Assert.Equal(SpeakerRole.KerbalPilot, launchSub!.SpeakerRole);
        Assert.Equal("Jebediah Kerman", launchSub.Speaker);

        var valSnap = new TelemetrySnapshot
        {
            VesselName = "Val Orbital",
            IsManned = true,
            CrewNames = ["Valentina Kerman"],
            CommNetState = CommNetState.Green
        };

        SubtitleItem? orbitSub = await director.ProcessEventNowAsync(new FlightEventRequest
        {
            EventType = FlightEventType.OrbitAchieved,
            TelemetrySnapshot = valSnap
        });
        Assert.NotNull(orbitSub);
        Assert.Equal(SpeakerRole.KerbalPilot, orbitSub!.SpeakerRole);
        Assert.Equal("Valentina Kerman", orbitSub.Speaker);

        // Ground-control event routes to MissionControl
        SubtitleItem? maxQSub = await director.ProcessEventNowAsync(new FlightEventRequest
        {
            EventType = FlightEventType.MaxQ,
            TelemetrySnapshot = jebSnap
        });
        Assert.NotNull(maxQSub);
        Assert.Equal(SpeakerRole.MissionControl, maxQSub!.SpeakerRole);

        // Manned with empty CrewNames must not NullRef
        var emptyCrewSnap = new TelemetrySnapshot { VesselName = "Mystery Pod", IsManned = true, CrewNames = [] };
        SubtitleItem? emptyCrewSub = await director.ProcessEventNowAsync(new FlightEventRequest
        {
            EventType = FlightEventType.Launch,
            TelemetrySnapshot = emptyCrewSnap
        });
        Assert.NotNull(emptyCrewSub);
        Assert.False(string.IsNullOrWhiteSpace(emptyCrewSub!.Speaker));

        // Unmanned probe NEVER selects Kerbal roles
        var probeSnap = new TelemetrySnapshot
        {
            VesselName = "Voyager-1",
            BodyName = "Eve",
            IsManned = false,
            CrewNames = []
        };

        SubtitleItem? pingSub = await director.ProcessEventNowAsync(new FlightEventRequest
        {
            EventType = FlightEventType.ScienceTransmission,
            TelemetrySnapshot = probeSnap
        });
        Assert.NotNull(pingSub);
        Assert.True(pingSub!.IsProbePing);
        Assert.Equal(SpeakerRole.Probe, pingSub.SpeakerRole);
        Assert.Equal(string.Empty, pingSub.SpanishText);

        SubtitleItem? probeOrbit = await director.ProcessEventNowAsync(new FlightEventRequest
        {
            EventType = FlightEventType.OrbitAchieved,
            TelemetrySnapshot = probeSnap
        });
        Assert.NotNull(probeOrbit);
        Assert.False(probeOrbit!.IsProbePing);
        Assert.Equal(SpeakerRole.MissionControl, probeOrbit.SpeakerRole);
    }

    [Fact]
    public async Task EnqueueEvent_DebouncesDuplicatesAndPrioritizesCriticalEvents()
    {
        var fakeLlm = new FakeLlmGenerator { ArtificialDelayMs = 40 };
        using var playback = new AudioPlaybackService(new AudioPlaybackOptions { NoAudioDevice = true });
        await using var director = new ChatterDirector(
            fakeLlm,
            new FakeTtsSynthesizer(),
            playback,
            new ChatterDirectorOptions(EnablePeriodicScheduler: false, EventCooldownSeconds: 2.5));

        var snap = new TelemetrySnapshot { IsManned = true, CrewNames = ["Jebediah Kerman"] };

        // 6 rapid StageSeparation duplicates: only 1st accepted
        int accepted = 0;
        for (int i = 0; i < 6; i++)
        {
            if (director.EnqueueEvent(new FlightEventRequest { EventType = FlightEventType.StageSeparation, TelemetrySnapshot = snap }))
            {
                accepted++;
            }
        }
        Assert.Equal(1, accepted);

        // Also enqueue low-priority IdleChatter then high-priority HardReentry
        Assert.True(director.EnqueueEvent(new FlightEventRequest { EventType = FlightEventType.IdleChatter, TelemetrySnapshot = snap }));
        Assert.True(director.EnqueueEvent(new FlightEventRequest { EventType = FlightEventType.HardReentry, TelemetrySnapshot = snap }));

        DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline && director.GetChatterSince(0).Items.Count < 3)
        {
            await Task.Delay(30);
        }

        List<SubtitleItem> items = director.GetChatterSince(0).Items;
        Assert.Equal(3, items.Count);

        int idxHard = items.FindIndex(i => i.EventType == FlightEventType.HardReentry);
        int idxIdle = items.FindIndex(i => i.EventType == FlightEventType.IdleChatter);
        Assert.True(idxHard >= 0 && idxIdle >= 0);
        Assert.True(idxHard < idxIdle, "HardReentry (priority 3) should preempt IdleChatter (priority 0).");
    }

    [Fact]
    public async Task ApplyConfig_SwitchesLanguageAndGetChatterSincePaginatesCleanly()
    {
        using var playback = new AudioPlaybackService(new AudioPlaybackOptions { NoAudioDevice = true });
        await using var director = new ChatterDirector(
            new FakeLlmGenerator(),
            new FakeTtsSynthesizer(),
            playback,
            new ChatterDirectorOptions(DefaultLanguage: DisplayLanguage.En, EnablePeriodicScheduler: false));

        var snap = new TelemetrySnapshot { IsManned = true, CrewNames = ["Jebediah Kerman"] };

        SubtitleItem? first = await director.ProcessEventNowAsync(new FlightEventRequest { EventType = FlightEventType.Launch, TelemetrySnapshot = snap });
        Assert.NotNull(first);
        Assert.Equal(DisplayLanguage.En, first!.DisplayLanguage);
        Assert.Equal(first.TextEn, first.TextDisplay);
        Assert.Equal("en", director.GetHealthStatus().ActiveLanguage);

        // Invalid language code must be ignored safely
        director.ApplyConfig(new CompanionConfigUpdate { Language = "fr" });
        Assert.Equal("en", director.GetHealthStatus().ActiveLanguage);

        // Toggle to German
        director.ApplyConfig(new CompanionConfigUpdate { Language = "de" });
        Assert.Equal("de", director.GetHealthStatus().ActiveLanguage);

        SubtitleItem? second = await director.ProcessEventNowAsync(new FlightEventRequest { EventType = FlightEventType.Meco, TelemetrySnapshot = snap });
        Assert.NotNull(second);
        Assert.Equal(DisplayLanguage.De, second!.DisplayLanguage);
        Assert.Equal(second.TextDe, second.TextDisplay);

        // Incremental cursor pagination
        ChatterPollResponse afterFirst = director.GetChatterSince(first.Id);
        Assert.Single(afterFirst.Items);
        Assert.Equal(second.Id, afterFirst.Items[0].Id);

        Assert.Empty(director.GetChatterSince(999_999_999).Items);
        Assert.Equal(2, director.GetChatterSince(-1).Items.Count);
    }

    [Fact]
    public async Task CommNetStates_NoSignalSilent_PlasmaBlackoutCrackle_GreenAndOrangePlayAndExport()
    {
        string wavDir = Path.Combine(_tempRoot, "wav_commnet");
        using var playback = new AudioPlaybackService(new AudioPlaybackOptions { NoAudioDevice = true });
        await using var director = new ChatterDirector(
            new FakeLlmGenerator(),
            new FakeTtsSynthesizer(),
            playback,
            new ChatterDirectorOptions(WavOutDir: wavDir, EnablePeriodicScheduler: false));

        // 1. NoSignal -> zero audio, no playback entry, no WAV
        var noSigSnap = new TelemetrySnapshot { IsManned = true, CrewNames = ["Jebediah Kerman"], CommNetState = CommNetState.NoSignal };
        SubtitleItem? noSigSub = await director.ProcessEventNowAsync(new FlightEventRequest { EventType = FlightEventType.Launch, TelemetrySnapshot = noSigSnap });
        Assert.NotNull(noSigSub);
        Assert.Equal(0.0, noSigSub!.DurationSec);
        Assert.Equal(0, playback.PlayedCount);
        Assert.False(Directory.Exists(wavDir) && Directory.GetFiles(wavDir, "*.wav").Length > 0);

        // 2. PlasmaBlackout -> 1.0 s crackle burst (44100 samples)
        var blackoutSnap = new TelemetrySnapshot { IsManned = true, CrewNames = ["Jebediah Kerman"], CommNetState = CommNetState.PlasmaBlackout, InPlasma = true };
        SubtitleItem? blackoutSub = await director.ProcessEventNowAsync(new FlightEventRequest { EventType = FlightEventType.HardReentry, TelemetrySnapshot = blackoutSnap });
        Assert.NotNull(blackoutSub);
        Assert.Equal(CommNetState.PlasmaBlackout, blackoutSub!.CommNetState);
        Assert.Equal(1.0, blackoutSub.DurationSec, precision: 2);
        await playback.WaitForPlaybackIdleAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(1, playback.PlayedCount);

        // 3. Green & Orange -> voice audio + WAV export
        var greenSnap = new TelemetrySnapshot { IsManned = true, CrewNames = ["Jebediah Kerman"], CommNetState = CommNetState.Green };
        SubtitleItem? greenSub = await director.ProcessEventNowAsync(new FlightEventRequest { EventType = FlightEventType.OrbitAchieved, TelemetrySnapshot = greenSnap });
        Assert.NotNull(greenSub);
        Assert.True(greenSub!.DurationSec > 0.5);

        var orangeSnap = new TelemetrySnapshot { IsManned = true, CrewNames = ["Valentina Kerman"], CommNetState = CommNetState.Orange };
        SubtitleItem? orangeSub = await director.ProcessEventNowAsync(new FlightEventRequest { EventType = FlightEventType.Landing, TelemetrySnapshot = orangeSnap });
        Assert.NotNull(orangeSub);
        Assert.True(orangeSub!.DurationSec > 0.5);

        await playback.WaitForPlaybackIdleAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(3, playback.PlayedCount);
        Assert.Equal(3, Directory.GetFiles(wavDir, "*.wav").Length);
    }

    [Fact]
    public async Task IdleScheduler_RespectsInFlightPausedAndFrequency()
    {
        using var playback = new AudioPlaybackService(new AudioPlaybackOptions { NoAudioDevice = true });
        await using var director = new ChatterDirector(
            new FakeLlmGenerator(),
            new FakeTtsSynthesizer(),
            playback,
            new ChatterDirectorOptions(IdleChatterEnabled: true, ChatterFrequencySeconds: 2.0, EnablePeriodicScheduler: true));

        // PRELAUNCH / InFlight=false must suppress idle chatter
        director.UpdateTelemetry(new TelemetrySnapshot { Situation = "PRELAUNCH", InFlight = false, IsPaused = false, IsManned = true, CrewNames = ["Jebediah Kerman"] });
        await Task.Delay(2600);
        Assert.Empty(director.GetChatterSince(0).Items);

        // InFlight + unpaused + 2s frequency should emit IdleChatter
        director.UpdateTelemetry(new TelemetrySnapshot { Situation = "ORBITING", InFlight = true, IsPaused = false, IsManned = true, CrewNames = ["Jebediah Kerman"] });
        DateTime deadline = DateTime.UtcNow.AddSeconds(6);
        while (DateTime.UtcNow < deadline && director.GetChatterSince(0).Items.Count == 0)
        {
            await Task.Delay(100);
        }

        List<SubtitleItem> items = director.GetChatterSince(0).Items;
        Assert.NotEmpty(items);
        Assert.Equal(FlightEventType.IdleChatter, items[0].EventType);
    }

    [Fact]
    public async Task EnqueueEvent_QueueFull_DoesNotEvictHigherOrEqualPriority_AndSkipsCooldownWhenRejected()
    {
        var gateLlm = new BlockingFakeLlmGenerator();
        using var playback = new AudioPlaybackService(new AudioPlaybackOptions { NoAudioDevice = true });
        await using var director = new ChatterDirector(
            gateLlm,
            new FakeTtsSynthesizer(),
            playback,
            new ChatterDirectorOptions(
                MaxQueueDepth: 3,
                EnablePeriodicScheduler: false,
                EventCooldownSeconds: 10.0,
                AlertCooldownSeconds: 10.0));

        var snap = new TelemetrySnapshot { IsManned = true, CrewNames = ["Jebediah Kerman"], CommNetState = CommNetState.Green };

        // Start 1 event so worker holds _processLock while we fill all 3 queue slots.
        Assert.True(director.EnqueueEvent(new FlightEventRequest { EventType = FlightEventType.ManualTest, TelemetrySnapshot = snap }));
        await gateLlm.FirstCallEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Fill all 3 slots with Priority-3 alerts.
        Assert.True(director.EnqueueEvent(new FlightEventRequest { EventType = FlightEventType.Crash, TelemetrySnapshot = snap }));
        Assert.True(director.EnqueueEvent(new FlightEventRequest { EventType = FlightEventType.HardReentry, TelemetrySnapshot = snap }));
        Assert.True(director.EnqueueEvent(new FlightEventRequest { EventType = FlightEventType.LowFuel, TelemetrySnapshot = snap }));

        // Lower-priority (Eva=1) and equal-priority (PlasmaBlackoutEnter=3) MUST be rejected without evicting any Priority-3 item.
        Assert.False(director.EnqueueEvent(new FlightEventRequest { EventType = FlightEventType.Eva, TelemetrySnapshot = snap }));
        Assert.False(director.EnqueueEvent(new FlightEventRequest { EventType = FlightEventType.PlasmaBlackoutEnter, TelemetrySnapshot = snap }));

        gateLlm.ReleaseFirstCall.TrySetResult();

        DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline && director.GetChatterSince(0).Items.Count < 4)
        {
            await Task.Delay(20);
        }

        List<FlightEventType> processed = director.GetChatterSince(0).Items.Select(i => i.EventType).ToList();
        Assert.Equal(4, processed.Count);
        Assert.Contains(FlightEventType.Crash, processed);
        Assert.Contains(FlightEventType.HardReentry, processed);
        Assert.Contains(FlightEventType.LowFuel, processed);
        Assert.DoesNotContain(FlightEventType.Eva, processed);
        Assert.DoesNotContain(FlightEventType.PlasmaBlackoutEnter, processed);

        // Rejected events MUST NOT have recorded cooldowns, so they can be enqueued immediately once space frees.
        Assert.True(director.EnqueueEvent(new FlightEventRequest { EventType = FlightEventType.Eva, TelemetrySnapshot = snap }));
        Assert.True(director.EnqueueEvent(new FlightEventRequest { EventType = FlightEventType.PlasmaBlackoutEnter, TelemetrySnapshot = snap }));

        // Wait for those 2 to drain as well before testing positive higher-priority eviction.
        deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline && director.GetChatterSince(0).Items.Count < 6)
        {
            await Task.Delay(20);
        }

        // Now verify strictly higher-priority item DOES evict lowest-priority item.
        var gateLlm2 = new BlockingFakeLlmGenerator();
        await using var director2 = new ChatterDirector(
            gateLlm2,
            new FakeTtsSynthesizer(),
            playback,
            new ChatterDirectorOptions(MaxQueueDepth: 3, EnablePeriodicScheduler: false, EventCooldownSeconds: 0.0, AlertCooldownSeconds: 0.0));

        Assert.True(director2.EnqueueEvent(new FlightEventRequest { EventType = FlightEventType.ManualTest, TelemetrySnapshot = snap }));
        await gateLlm2.FirstCallEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(director2.EnqueueEvent(new FlightEventRequest { EventType = FlightEventType.Eva, TelemetrySnapshot = snap }));
        Assert.True(director2.EnqueueEvent(new FlightEventRequest { EventType = FlightEventType.BoardVessel, TelemetrySnapshot = snap }));
        Assert.True(director2.EnqueueEvent(new FlightEventRequest { EventType = FlightEventType.ScienceTransmission, TelemetrySnapshot = snap }));
        Assert.True(director2.EnqueueEvent(new FlightEventRequest { EventType = FlightEventType.Crash, TelemetrySnapshot = snap }));

        gateLlm2.ReleaseFirstCall.TrySetResult();
        deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline && director2.GetChatterSince(0).Items.Count < 4)
        {
            await Task.Delay(20);
        }

        List<FlightEventType> processed2 = director2.GetChatterSince(0).Items.Select(i => i.EventType).ToList();
        Assert.Contains(FlightEventType.Crash, processed2);
        Assert.DoesNotContain(FlightEventType.Eva, processed2);
    }

    [Fact]
    public async Task ProcessEventNowAsync_ConcurrentDisposeAsync_NeverLeaksSemaphoreSlimObjectDisposed()
    {
        var snap = new TelemetrySnapshot { IsManned = true, CrewNames = ["Jebediah Kerman"], CommNetState = CommNetState.Green };

        for (int round = 0; round < 20; round++)
        {
            using var playback = new AudioPlaybackService(new AudioPlaybackOptions { NoAudioDevice = true });
            var director = new ChatterDirector(
                new FakeLlmGenerator { ArtificialDelayMs = 15 },
                new FakeTtsSynthesizer(),
                playback,
                new ChatterDirectorOptions(EnablePeriodicScheduler: false));

            using var startGate = new ManualResetEventSlim(false);
            var tasks = new List<Task>();

            for (int w = 0; w < 4; w++)
            {
                tasks.Add(Task.Run(async () =>
                {
                    startGate.Wait();
                    try
                    {
                        await director.ProcessEventNowAsync(new FlightEventRequest
                        {
                            EventType = FlightEventType.ManualTest,
                            TelemetrySnapshot = snap
                        });
                    }
                    catch (OperationCanceledException)
                    {
                        // Expected on concurrent disposal.
                    }
                    catch (ObjectDisposedException ex)
                    {
                        Assert.NotEqual("System.Threading.SemaphoreSlim", ex.ObjectName);
                        Assert.Equal(typeof(ChatterDirector).FullName, ex.ObjectName);
                    }
                }));
            }

            tasks.Add(Task.Run(async () =>
            {
                startGate.Wait();
                await Task.Delay(round % 10);
                await director.DisposeAsync();
            }));

            startGate.Set();
            await Task.WhenAll(tasks);
        }
    }

    [Fact]
    public async Task ExecuteEvent_DoesNotHoldProcessLockDuringActivePlayback_SubtitlesImmediatelyAvailable()
    {
        using var playback = new AudioPlaybackService(new AudioPlaybackOptions
        {
            NoAudioDevice = true,
            SimulateRealtimeDelayInHeadless = true
        });
        await using var director = new ChatterDirector(
            new FakeLlmGenerator(),
            new FakeTtsSynthesizer(),
            playback,
            new ChatterDirectorOptions(EnablePeriodicScheduler: false));

        var snap = new TelemetrySnapshot { IsManned = true, CrewNames = ["Jebediah Kerman"], CommNetState = CommNetState.Green, InFlight = true };

        var sw = System.Diagnostics.Stopwatch.StartNew();
        SubtitleItem? sub = await director.ProcessEventNowAsync(new FlightEventRequest
        {
            EventType = FlightEventType.Launch,
            TelemetrySnapshot = snap
        }).WaitAsync(TimeSpan.FromMilliseconds(500));
        sw.Stop();

        Assert.NotNull(sub);
        Assert.Single(director.GetChatterSince(0).Items);
        Assert.Equal(1, director.GetHealthStatus().TotalTransmissions);
        Assert.True(sw.ElapsedMilliseconds < 500, $"Subtitle returned too slowly ({sw.ElapsedMilliseconds} ms).");
    }

    [Fact]
    public async Task ExecuteEvent_WhilePaused_EmitsSubtitleImmediatelyWithoutBlockingSubsequentCrash()
    {
        using var playback = new AudioPlaybackService(new AudioPlaybackOptions { NoAudioDevice = true });
        await using var director = new ChatterDirector(
            new FakeLlmGenerator(),
            new FakeTtsSynthesizer(),
            playback,
            new ChatterDirectorOptions(EnablePeriodicScheduler: false));

        var pausedSnap = new TelemetrySnapshot
        {
            IsManned = true,
            CrewNames = ["Jebediah Kerman"],
            CommNetState = CommNetState.Green,
            InFlight = true,
            IsPaused = true
        };
        director.UpdateTelemetry(pausedSnap);

        SubtitleItem? manualSub = await director.ProcessEventNowAsync(new FlightEventRequest
        {
            EventType = FlightEventType.ManualTest,
            TelemetrySnapshot = pausedSnap
        }).WaitAsync(TimeSpan.FromMilliseconds(500));
        Assert.NotNull(manualSub);

        SubtitleItem? crashSub = await director.ProcessEventNowAsync(new FlightEventRequest
        {
            EventType = FlightEventType.Crash,
            TelemetrySnapshot = pausedSnap
        }).WaitAsync(TimeSpan.FromMilliseconds(500));
        Assert.NotNull(crashSub);

        Assert.Equal(2, director.GetChatterSince(0).Items.Count);
        Assert.Equal(0, playback.PlayedCount);

        // Unpausing drains both queued clips cleanly
        director.UpdateTelemetry(new TelemetrySnapshot
        {
            IsManned = true,
            CrewNames = ["Jebediah Kerman"],
            CommNetState = CommNetState.Green,
            InFlight = true,
            IsPaused = false
        });
        await playback.WaitForPlaybackIdleAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(2, playback.PlayedCount);
    }

    [Fact]
    public void ResolveSpeaker_MultiCrewRotation_NeverStarvesOddIndexedCrew()
    {
        var twoCrew = new TelemetrySnapshot { IsManned = true, CrewNames = ["Jebediah Kerman", "Valentina Kerman"] };
        var fourCrew = new TelemetrySnapshot { IsManned = true, CrewNames = ["Jebediah Kerman", "Valentina Kerman", "Bill Kerman", "Bob Kerman"] };

        foreach (FlightEventType evt in new[] { FlightEventType.IdleChatter, FlightEventType.StageSeparation, FlightEventType.ManualTest })
        {
            var twoCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            var fourCounts = new Dictionary<string, int>(StringComparer.Ordinal);

            for (long r = 0; r < 20; r++)
            {
                var (_, s2, _) = ChatterDirector.ResolveSpeaker(evt, twoCrew, r);
                twoCounts[s2] = twoCounts.GetValueOrDefault(s2) + 1;

                var (_, s4, _) = ChatterDirector.ResolveSpeaker(evt, fourCrew, r);
                fourCounts[s4] = fourCounts.GetValueOrDefault(s4) + 1;
            }

            Assert.True(twoCounts.GetValueOrDefault("CapCom") >= 8);
            Assert.True(twoCounts.GetValueOrDefault("Jebediah Kerman") >= 4);
            Assert.True(twoCounts.GetValueOrDefault("Valentina Kerman") >= 4);

            Assert.True(fourCounts.GetValueOrDefault("CapCom") >= 8);
            Assert.True(fourCounts.GetValueOrDefault("Jebediah Kerman") >= 2);
            Assert.True(fourCounts.GetValueOrDefault("Valentina Kerman") >= 2);
            Assert.True(fourCounts.GetValueOrDefault("Bill Kerman") >= 2);
            Assert.True(fourCounts.GetValueOrDefault("Bob Kerman") >= 2);
        }

        // long.MinValue boundary check must not throw OverflowException
        var minRot = ChatterDirector.ResolveSpeaker(FlightEventType.IdleChatter, fourCrew, long.MinValue);
        Assert.False(string.IsNullOrWhiteSpace(minRot.SpeakerName));
    }

    [Fact]
    public async Task AmbienceChannel_StartsOnInFlightGreen_StopsOnPausedOrNoSignal_AndDominatesSub300Hz()
    {
        string wavDir = Path.Combine(_tempRoot, "wav_ambience");
        using var playback = new AudioPlaybackService(new AudioPlaybackOptions { NoAudioDevice = true });
        await using var director = new ChatterDirector(
            new FakeLlmGenerator(),
            new FakeTtsSynthesizer(),
            playback,
            new ChatterDirectorOptions(WavOutDir: wavDir, AmbienceEnabled: true, EnablePeriodicScheduler: false));

        director.UpdateTelemetry(new TelemetrySnapshot
        {
            IsManned = true,
            CrewNames = ["Jebediah Kerman"],
            CommNetState = CommNetState.Green,
            InFlight = true,
            IsPaused = false,
            MasterVolume = 0.8f,
            VoiceVolume = 0.0f
        });

        DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(2);
        while (DateTime.UtcNow < deadline && (!playback.IsAmbiencePlaying || playback.AmbienceFramesGenerated <= 0))
        {
            await Task.Delay(25);
        }

        Assert.True(playback.IsAmbiencePlaying);
        Assert.True(playback.AmbienceFramesGenerated > 0);
        Assert.True(director.GetHealthStatus().AmbiencePlaying);

        // Numbered top-level wavDir must remain empty so voice/probe counts never shift
        Assert.Empty(Directory.GetFiles(wavDir, "*.wav"));
        string ambWav = Path.Combine(wavDir, "ambience", "ambience_bed.wav");
        Assert.True(File.Exists(ambWav));
        WavData bed = WavWriter.ReadFromFile(ambWav);
        var bands = AudioTestHelpers.ComputeBandEnergyFractions(AudioTestHelpers.ComputeWelchPsd(bed.Samples));
        Assert.True(bands.Lt300 >= 0.80, $"Expected >=80% sub-300Hz ambience energy, got {bands.Lt300:P1}");

        // Pause -> immediately inactive
        director.UpdateTelemetry(new TelemetrySnapshot { InFlight = true, IsPaused = true, CommNetState = CommNetState.Green, MasterVolume = 0.8f });
        Assert.False(playback.IsAmbiencePlaying);

        // NoSignal -> inactive
        director.UpdateTelemetry(new TelemetrySnapshot { InFlight = true, IsPaused = false, CommNetState = CommNetState.NoSignal, MasterVolume = 0.8f });
        Assert.False(playback.IsAmbiencePlaying);

        // Re-enable Green, then disable via ApplyConfig
        director.UpdateTelemetry(new TelemetrySnapshot { InFlight = true, IsPaused = false, CommNetState = CommNetState.Green, MasterVolume = 0.8f });
        Assert.True(playback.IsAmbiencePlaying);
        director.ApplyConfig(new CompanionConfigUpdate { AmbienceEnabled = false });
        Assert.False(playback.IsAmbiencePlaying);
    }

    [Fact]
    public async Task IdleScheduler_DuringPlasmaBlackout_EmitsBoundedStaticBurstsWithinConfiguredCadence()
    {
        using var playback = new AudioPlaybackService(new AudioPlaybackOptions { NoAudioDevice = true });
        await using var director = new ChatterDirector(
            new FakeLlmGenerator(),
            new FakeTtsSynthesizer(),
            playback,
            new ChatterDirectorOptions(IdleChatterEnabled: true, ChatterFrequencySeconds: 2.0, EnablePeriodicScheduler: true));

        director.UpdateTelemetry(new TelemetrySnapshot
        {
            Situation = "FLYING",
            InFlight = true,
            IsPaused = false,
            InPlasma = true,
            CommNetState = CommNetState.PlasmaBlackout,
            IsManned = true,
            CrewNames = ["Jebediah Kerman"]
        });

        await Task.Delay(3200);
        List<SubtitleItem> items = director.GetChatterSince(0).Items;
        Assert.InRange(items.Count, 1, 2);
        Assert.All(items, i =>
        {
            Assert.Equal(FlightEventType.IdleChatter, i.EventType);
            Assert.Equal(CommNetState.PlasmaBlackout, i.CommNetState);
            Assert.Equal(1.0, i.DurationSec, precision: 2);
        });
    }

    private sealed class BlockingFakeLlmGenerator : ILlmTextGenerator
    {
        private int _calls;
        public TaskCompletionSource FirstCallEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseFirstCall { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool IsReady => true;
        public string ActiveDevice => "NPU";
        public string DeviceFullName => "Intel(R) AI Boost";
        public string ModelName => "Qwen2.5-1.5B-Instruct-int4-ov";
        public bool CacheHit => true;
        public long LoadTimeMs => 10;
        public string? InitError => null;

        public async Task<LlmChatterResult> GenerateChatterAsync(
            FlightEventType eventType,
            TelemetrySnapshot telemetry,
            SpeakerRole speakerRole,
            string speakerName,
            string? details,
            DisplayLanguage activeLanguage,
            CancellationToken ct = default)
        {
            if (Interlocked.Increment(ref _calls) == 1)
            {
                FirstCallEntered.TrySetResult();
                await ReleaseFirstCall.Task.WaitAsync(ct);
            }

            return LlmFallbackTemplates.Generate(eventType, telemetry, speakerRole, speakerName, details, "fake", ActiveDevice, CacheHit);
        }
    }

    private sealed class FakeLlmGenerator : ILlmTextGenerator
    {
        public int ArtificialDelayMs { get; init; }
        public bool IsReady => true;
        public string ActiveDevice => "NPU";
        public string DeviceFullName => "Intel(R) AI Boost";
        public string ModelName => "Qwen2.5-1.5B-Instruct-int4-ov";
        public bool CacheHit => true;
        public long LoadTimeMs => 10;
        public string? InitError => null;

        public async Task<LlmChatterResult> GenerateChatterAsync(
            FlightEventType eventType,
            TelemetrySnapshot telemetry,
            SpeakerRole speakerRole,
            string speakerName,
            string? details,
            DisplayLanguage activeLanguage,
            CancellationToken ct = default)
        {
            if (ArtificialDelayMs > 0)
            {
                await Task.Delay(ArtificialDelayMs, ct);
            }

            return LlmFallbackTemplates.Generate(eventType, telemetry, speakerRole, speakerName, details, "fake", ActiveDevice, CacheHit);
        }
    }

    private sealed class FakeTtsSynthesizer : ISpeechSynthesizer
    {
        public bool IsReady => true;
        public string TtsDevice => "CPU";
        public string TtsFallbackReason => "Synthetic test synthesizer";
        public string? InitError => null;

        public Task<TtsSynthesisResult> SynthesizeAsync(
            string spanishText,
            SpeakerRole speakerRole,
            string? speakerName = null,
            CancellationToken ct = default)
        {
            // Generate 1.2s voiced multi-harmonic speech-like waveform at 44100 Hz
            const int sr = KerbaleseDsp.SampleRate;
            int len = (int)(1.2 * sr);
            float[] samples = new float[len];
            double f0 = speakerRole == SpeakerRole.MissionControl ? 120.0 : 145.0;
            for (int i = 0; i < len; i++)
            {
                double t = (double)i / sr;
                double env = Math.Sin(Math.PI * (i % 11025) / 11025.0);
                samples[i] = (float)(0.45 * env * (
                    0.6 * Math.Sin(2.0 * Math.PI * f0 * t) +
                    0.3 * Math.Sin(2.0 * Math.PI * 2.0 * f0 * t) +
                    0.2 * Math.Sin(2.0 * Math.PI * 3.0 * f0 * t)));
            }

            return Task.FromResult(new TtsSynthesisResult(samples, sr, "fake-es", 0, TtsDevice, TtsFallbackReason));
        }
    }
}
