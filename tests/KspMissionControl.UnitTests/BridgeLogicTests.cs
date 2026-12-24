using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using KspMissionControl.Bridge.Core;
using KspMissionControl.Contracts;
using Xunit;

namespace KspMissionControl.UnitTests;

public sealed class BridgeLogicTests
{
    [Fact]
    public void BridgeJsonSerializer_ProducesCamelCaseWithPascalCaseEnumsAndSanitizesNaN()
    {
        var snapshot = BridgeJsonSerializer.SanitizeTelemetry(new TelemetrySnapshot
        {
            VesselName = "Kerbal X",
            BodyName = "Kerbin",
            Situation = "FLYING",
            AltitudeM = double.NaN,
            SpeedMps = double.PositiveInfinity,
            FuelFraction = 1.4,
            SignalStrength = -0.2,
            MasterVolume = float.NaN,
            VoiceVolume = 2.0f,
            CommNetState = CommNetState.PlasmaBlackout
        });

        Assert.Equal(0.0, snapshot.AltitudeM);
        Assert.Equal(0.0, snapshot.SpeedMps);
        Assert.Equal(1.0, snapshot.FuelFraction);
        Assert.Equal(0.0, snapshot.SignalStrength);
        Assert.Equal(1.0f, snapshot.MasterVolume);
        Assert.Equal(1.0f, snapshot.VoiceVolume);

        var req = new FlightEventRequest
        {
            EventType = FlightEventType.StageSeparation,
            TelemetrySnapshot = snapshot,
            Details = "Stage 1"
        };

        string json = BridgeJsonSerializer.Serialize(req);
        Assert.Contains("\"eventType\":\"StageSeparation\"", json);
        Assert.Contains("\"commNetState\":\"PlasmaBlackout\"", json);
        Assert.Contains("\"vesselName\":\"Kerbal X\"", json);

        var roundTrip = BridgeJsonSerializer.Deserialize<FlightEventRequest>(json);
        Assert.NotNull(roundTrip);
        Assert.Equal(FlightEventType.StageSeparation, roundTrip!.EventType);
        Assert.Equal(CommNetState.PlasmaBlackout, roundTrip.TelemetrySnapshot.CommNetState);
    }

    [Fact]
    public void CompanionProcessSupport_ResolvesPluginDataExeAndBuildsCliArgs()
    {
        string fakeRoot = Path.Combine(AppContext.BaseDirectory, "fake_ksp_root");
        string localAppData = Path.Combine(AppContext.BaseDirectory, "fake_local_appdata");

        CompanionLaunchPaths paths = CompanionProcessSupport.ResolvePaths(fakeRoot, localAppData);
        Assert.EndsWith(
            Path.Combine("GameData", "KerbalMissionControl", "PluginData", "Companion", "KspMissionControl.Companion.exe"),
            paths.CompanionExePath);
        Assert.Equal(Path.GetFullPath(Path.Combine(fakeRoot, "GameData", "KerbalMissionControl", "PluginData", "Companion", "models")), paths.ModelsDir);
        Assert.Equal(Path.GetFullPath(Path.Combine(fakeRoot, "GameData", "KerbalMissionControl", "PluginData", "Companion", "ov_cache")), paths.CacheDir);

        int port = CompanionProcessSupport.AllocateFreeLoopbackPort();
        Assert.InRange(port, 1024, 65535);

        string args = CompanionProcessSupport.BuildCompanionArguments(port, 4242, paths.ModelsDir, paths.CacheDir);
        Assert.Contains($"--serve --port {port} --parent-pid 4242", args);
        Assert.Contains($"--models-dir \"{paths.ModelsDir}\"", args);
        Assert.Contains($"--cache-dir \"{paths.CacheDir}\"", args);
    }

    [Fact]
    public void JobObjectNative_CreatesKillOnCloseJobWithValidX64StructSize()
    {
        Assert.Equal(144, Marshal.SizeOf(typeof(JobObjectNative.JOBOBJECT_EXTENDED_LIMIT_INFORMATION)));
        using SafeJobHandle handle = JobObjectNative.CreateKillOnCloseJob(out int lastError);
        Assert.NotNull(handle);
        Assert.False(handle.IsInvalid);
        Assert.Equal(0, lastError);
    }

    [Theory]
    [InlineData(true, true, true, 4, 1.0, CommNetState.PlasmaBlackout)]
    [InlineData(false, false, true, 4, 1.0, CommNetState.NoSignal)]
    [InlineData(false, true, false, 4, 1.0, CommNetState.NoSignal)]
    [InlineData(false, true, true, 0, 0.9, CommNetState.NoSignal)]
    [InlineData(false, true, true, 2, 0.3, CommNetState.Orange)]
    [InlineData(false, true, true, 4, 0.9, CommNetState.Green)]
    public void FlightTelemetryEvaluator_ResolvesCommNetStatesAccurately(
        bool inPlasma,
        bool isConnected,
        bool isConnectedHome,
        int signalLevel,
        double signalStrength,
        CommNetState expected)
    {
        CommNetState actual = FlightTelemetryEvaluator.ResolveCommNetState(
            inPlasma,
            isConnected,
            isConnectedHome,
            signalLevel,
            signalStrength);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void FlightTelemetryEvaluator_DetectsLiftoffMaxQMecoPlasmaLowFuelAndLandingWithHysteresis()
    {
        var evaluator = new FlightTelemetryEvaluator();

        // 1. Prelaunch baseline
        var ev1 = evaluator.Evaluate(new VesselTelemetryInput
        {
            VesselId = "v1",
            VesselName = "Kerbal X",
            Situation = "PRELAUNCH",
            AltitudeM = 75,
            FuelFraction = 1.0,
            HasPropellantTank = true,
            AnyEngineActive = false,
            InFlight = true,
            UnscaledTimeSec = 1.0
        }, out _);
        Assert.Empty(ev1);

        // 2. Liftoff + rising Q
        var ev2 = evaluator.Evaluate(new VesselTelemetryInput
        {
            VesselId = "v1",
            VesselName = "Kerbal X",
            Situation = "FLYING",
            AltitudeM = 250,
            VerticalSpeedMps = 40,
            DynamicPressureKpa = 16.0,
            FuelFraction = 0.95,
            HasPropellantTank = true,
            AnyEngineActive = true,
            InFlight = true,
            UnscaledTimeSec = 2.0
        }, out _);
        Assert.Contains(ev2, e => e.EventType == FlightEventType.Liftoff);

        // 3. Max-Q passed (Q drops by >= 1.5 kPa from 16.0)
        var ev3 = evaluator.Evaluate(new VesselTelemetryInput
        {
            VesselId = "v1",
            VesselName = "Kerbal X",
            Situation = "FLYING",
            AltitudeM = 14000,
            VerticalSpeedMps = 420,
            DynamicPressureKpa = 13.8,
            FuelFraction = 0.55,
            HasPropellantTank = true,
            AnyEngineActive = true,
            InFlight = true,
            UnscaledTimeSec = 20.0
        }, out _);
        Assert.Contains(ev3, e => e.EventType == FlightEventType.MaxQ);

        // 4. MECO + LowFuel at high altitude
        var ev4 = evaluator.Evaluate(new VesselTelemetryInput
        {
            VesselId = "v1",
            VesselName = "Kerbal X",
            Situation = "SUB_ORBITAL",
            AltitudeM = 55000,
            VerticalSpeedMps = 300,
            DynamicPressureKpa = 0.1,
            FuelFraction = 0.08,
            HasPropellantTank = true,
            AnyEngineActive = false,
            InFlight = true,
            UnscaledTimeSec = 40.0
        }, out _);
        Assert.Contains(ev4, e => e.EventType == FlightEventType.Meco);
        Assert.Contains(ev4, e => e.EventType == FlightEventType.LowFuel);

        // 5. Hard reentry + Plasma blackout enter
        var ev5 = evaluator.Evaluate(new VesselTelemetryInput
        {
            VesselId = "v1",
            VesselName = "Kerbal X",
            Situation = "FLYING",
            AltitudeM = 32000,
            VerticalSpeedMps = -900,
            GeeForce = 5.4,
            DynamicPressureKpa = 22.0,
            FuelFraction = 0.08,
            HasPropellantTank = true,
            InPlasma = true,
            InFlight = true,
            UnscaledTimeSec = 80.0
        }, out _);
        Assert.Contains(ev5, e => e.EventType == FlightEventType.HardReentry);
        Assert.Contains(ev5, e => e.EventType == FlightEventType.PlasmaBlackoutEnter);

        // 6. Plasma blackout exit
        var ev6 = evaluator.Evaluate(new VesselTelemetryInput
        {
            VesselId = "v1",
            VesselName = "Kerbal X",
            Situation = "FLYING",
            AltitudeM = 12000,
            VerticalSpeedMps = -150,
            GeeForce = 1.4,
            DynamicPressureKpa = 8.0,
            FuelFraction = 0.08,
            HasPropellantTank = true,
            InPlasma = false,
            InFlight = true,
            UnscaledTimeSec = 100.0
        }, out _);
        Assert.Contains(ev6, e => e.EventType == FlightEventType.PlasmaBlackoutExit);

        // 7. Landing
        var ev7 = evaluator.Evaluate(new VesselTelemetryInput
        {
            VesselId = "v1",
            VesselName = "Kerbal X",
            Situation = "LANDED",
            AltitudeM = 68,
            VerticalSpeedMps = 0,
            FuelFraction = 0.08,
            HasPropellantTank = true,
            InFlight = true,
            UnscaledTimeSec = 130.0
        }, out _);
        Assert.Contains(ev7, e => e.EventType == FlightEventType.Landing);
    }

    [Fact]
    public void SubtitleQueueManager_DeduplicatesFadesAndBoundsHistory()
    {
        var queue = new SubtitleQueueManager(maxHistory: 3);

        queue.Enqueue(new[]
        {
            new SubtitleItem { Id = 1, Speaker = "CapCom", TextDe = "Eins", TextEn = "One", DurationSec = 4.5 },
            new SubtitleItem { Id = 1, Speaker = "CapCom", TextDe = "Dup", TextEn = "Dup", DurationSec = 4.5 },
            new SubtitleItem { Id = 2, Speaker = "Jeb", TextDe = "Zwei", TextEn = "Two", DurationSec = 4.5 },
            new SubtitleItem { Id = 3, Speaker = "Val", TextDe = "Drei", TextEn = "Three", DurationSec = 4.5 },
            new SubtitleItem { Id = 4, Speaker = "Gene", TextDe = "Vier", TextEn = "Four", DurationSec = 4.5 }
        });

        Assert.Equal(4, queue.LastPollId);
        List<SubtitleItem> history = queue.GetHistorySnapshot();
        Assert.Equal(3, history.Count);
        Assert.Equal(2, history[0].Id);
        Assert.Equal(4, history[2].Id);

        queue.Tick(10.0);
        SubtitleItem? mid = queue.GetActiveItem(12.0, out float midAlpha);
        Assert.NotNull(mid);
        Assert.Equal(1, mid!.Id);
        Assert.Equal(1.0f, midAlpha, 2);
        Assert.Equal("Eins", SubtitleQueueManager.ResolveDisplayText(mid, DisplayLanguage.De));
        Assert.Equal("One", SubtitleQueueManager.ResolveDisplayText(mid, DisplayLanguage.En));

        queue.Tick(14.8);
        SubtitleItem? next = queue.GetActiveItem(14.8, out float startAlpha);
        Assert.NotNull(next);
        Assert.Equal(2, next!.Id);
        Assert.True(startAlpha < 0.1f);
    }

    [Fact]
    public void SubtitleQueueManager_ClampsCompanionAudioDurationToUiRangeAndClearsOverlayAfterTimeout()
    {
        var queue = new SubtitleQueueManager();

        queue.Enqueue(new[]
        {
            new SubtitleItem { Id = 1, Speaker = "CapCom", TextEn = "Short audio", DurationSec = 1.0 },
            new SubtitleItem { Id = 2, Speaker = "Jeb", TextEn = "Long audio 8.5s", DurationSec = 8.5 },
            new SubtitleItem { Id = 3, Speaker = "Val", TextEn = "Very long audio 12.0s", DurationSec = 12.0 }
        });

        // Item 1: 1.0s Companion audio must clamp up to MinDisplayDurationSec (4.0s)
        queue.Tick(100.0);
        SubtitleItem? shortEarly = queue.GetActiveItem(102.0, out float shortMidAlpha);
        Assert.NotNull(shortEarly);
        Assert.Equal(1, shortEarly!.Id);
        Assert.Equal(1.0f, shortMidAlpha, 2);

        SubtitleItem? shortFading = queue.GetActiveItem(103.9, out float shortFadeAlpha);
        Assert.NotNull(shortFading);
        Assert.Equal(1, shortFading!.Id);
        Assert.InRange(shortFadeAlpha, 0.01f, 0.30f);

        // At 104.0s (4.0s elapsed), Item 1 clears and Item 2 (8.5s -> clamped to MaxDisplayDurationSec 6.5s) starts
        queue.Tick(104.0);
        SubtitleItem? longStart = queue.GetActiveItem(104.0, out _);
        Assert.NotNull(longStart);
        Assert.Equal(2, longStart!.Id);

        SubtitleItem? longFading = queue.GetActiveItem(110.2, out float longFadeAlpha);
        Assert.NotNull(longFading);
        Assert.Equal(2, longFading!.Id);
        Assert.InRange(longFadeAlpha, 0.01f, 0.60f);

        // Must clear at <= 6.5s (110.5s), NOT remain active for the raw 8.5s audio duration
        queue.Tick(110.5);
        SubtitleItem? veryLongStart = queue.GetActiveItem(110.5, out _);
        Assert.NotNull(veryLongStart);
        Assert.Equal(3, veryLongStart!.Id);

        // Item 3: 12.0s Companion audio also clamps to <= 6.5s and clears overlay cleanly to null at 117.0s
        SubtitleItem? veryLongActive = queue.GetActiveItem(116.8, out float veryLongFadeAlpha);
        Assert.NotNull(veryLongActive);
        Assert.Equal(3, veryLongActive!.Id);
        Assert.InRange(veryLongFadeAlpha, 0.01f, 0.50f);

        SubtitleItem? expiredBeforeTick = queue.GetActiveItem(117.0, out float expiredAlpha);
        Assert.Null(expiredBeforeTick);
        Assert.Equal(0.0f, expiredAlpha);

        queue.Tick(117.0);
        SubtitleItem? clearedAfterTick = queue.GetActiveItem(117.0, out float clearedAlpha);
        Assert.Null(clearedAfterTick);
        Assert.Equal(0.0f, clearedAlpha);
    }

    [Fact]
    public void FlightTelemetryEvaluator_ArmsLowFuelAtExactResetThreshold()
    {
        var evaluator = new FlightTelemetryEvaluator();

        // Initialize vessel at exact 0.20 propellant fraction (LowFuelResetThreshold)
        var initialEvents = evaluator.Evaluate(new VesselTelemetryInput
        {
            VesselId = "v_exact20",
            VesselName = "Minmus Lander",
            Situation = "FLYING",
            AltitudeM = 5000,
            FuelFraction = FlightTelemetryEvaluator.LowFuelResetThreshold,
            HasPropellantTank = true,
            AnyEngineActive = true,
            InFlight = true,
            UnscaledTimeSec = 1.0
        }, out _);
        Assert.Empty(initialEvents);

        // Drop below trigger threshold (<= 0.10) -> LowFuel must fire
        var lowFuelEvents = evaluator.Evaluate(new VesselTelemetryInput
        {
            VesselId = "v_exact20",
            VesselName = "Minmus Lander",
            Situation = "FLYING",
            AltitudeM = 4800,
            FuelFraction = 0.10,
            HasPropellantTank = true,
            AnyEngineActive = true,
            InFlight = true,
            UnscaledTimeSec = 2.0
        }, out _);
        Assert.Contains(lowFuelEvents, e => e.EventType == FlightEventType.LowFuel);
    }

    [Fact]
    public async System.Threading.Tasks.Task MainThreadUpdateBuffer_DefersConcurrentUpdatesUntilMainThreadDrain()
    {
        var queue = new SubtitleQueueManager();
        var buffer = new MainThreadUpdateBuffer();

        HealthStatus? mainThreadHealth = null;
        CommNetState mainThreadCommNet = CommNetState.Green;

        // Frame 1: seed initial item & health on main thread
        buffer.PostChatterPoll(new ChatterPollResponse
        {
            CurrentCommNetState = CommNetState.Green,
            Items = new List<SubtitleItem>
            {
                new SubtitleItem { Id = 1, Speaker = "CapCom", TextEn = "Initial", DurationSec = 4.6, CommNetState = CommNetState.Green }
            }
        });
        buffer.PostHealthStatus(new HealthStatus { Ready = true, TotalTransmissions = 1 });

        int drainedInitial = buffer.DrainAndApply(
            queue,
            10.0,
            h => mainThreadHealth = h,
            c => mainThreadCommNet = c);

        Assert.Equal(1, drainedInitial);
        Assert.Single(queue.GetHistorySnapshot());
        Assert.Equal(1, queue.LastPollId);
        SubtitleItem? frame1ActiveLayout = queue.GetActiveItem(10.0, out _);
        Assert.NotNull(frame1ActiveLayout);
        Assert.Equal(1, frame1ActiveLayout!.Id);
        Assert.Equal(1, mainThreadHealth!.TotalTransmissions);

        // Simulate concurrent ThreadPool arrivals between IMGUI Layout and Repaint passes
        var pollWorker = System.Threading.Tasks.Task.Run(() =>
        {
            for (long id = 2; id <= 21; id++)
            {
                buffer.PostChatterPoll(new ChatterPollResponse
                {
                    CurrentCommNetState = CommNetState.Orange,
                    Items = new List<SubtitleItem>
                    {
                        new SubtitleItem { Id = id, Speaker = "Jeb", TextEn = "Msg " + id, DurationSec = 4.5, CommNetState = CommNetState.Orange }
                    }
                });
            }
        });

        var healthWorkers = new System.Threading.Tasks.Task[4];
        for (int t = 0; t < healthWorkers.Length; t++)
        {
            int workerIndex = t;
            healthWorkers[t] = System.Threading.Tasks.Task.Run(() =>
            {
                for (int k = 1; k <= 5; k++)
                {
                    buffer.PostHealthStatus(new HealthStatus { Ready = true, TotalTransmissions = 1 + workerIndex * 5 + k });
                }
            });
        }

        await System.Threading.Tasks.Task.WhenAll(pollWorker, System.Threading.Tasks.Task.WhenAll(healthWorkers));

        // Before DrainAndApply (i.e. during Repaint of Frame 1), main-thread state MUST remain unchanged
        Assert.Single(queue.GetHistorySnapshot());
        Assert.Equal(1, queue.LastPollId);
        SubtitleItem? frame1ActiveRepaint = queue.GetActiveItem(10.0, out _);
        Assert.NotNull(frame1ActiveRepaint);
        Assert.Equal(1, frame1ActiveRepaint!.Id);
        Assert.Equal(1, mainThreadHealth!.TotalTransmissions);
        Assert.Equal(CommNetState.Green, mainThreadCommNet);

        // Frame 2 Update(): drain buffered updates strictly on main thread
        int drainedBatch = buffer.DrainAndApply(
            queue,
            10.5,
            h => mainThreadHealth = h,
            c => mainThreadCommNet = c);

        Assert.Equal(20, drainedBatch);
        Assert.Equal(21, queue.GetHistorySnapshot().Count);
        Assert.Equal(21, queue.LastPollId);
        Assert.Equal(CommNetState.Orange, mainThreadCommNet);
        Assert.True(mainThreadHealth!.TotalTransmissions > 1);
    }

    [Fact]
    public void FlightTelemetryEvaluator_EmptyVesselIdTick1_InitializesBaselineWithZeroEvents()
    {
        var evaluator = new FlightTelemetryEvaluator();
        var events = evaluator.Evaluate(new VesselTelemetryInput
        {
            VesselId = string.Empty,
            VesselName = "Anonymous Ship",
            Situation = "FLYING",
            InPlasma = true,
            InFlight = true,
            UnscaledTimeSec = 1.0
        }, out _);

        Assert.Empty(events);
    }

    [Fact]
    public void FlightTelemetryEvaluator_NaNSignalStrength_YieldsNoSignalAndZeroStrength()
    {
        var evaluator = new FlightTelemetryEvaluator();
        var events = evaluator.Evaluate(new VesselTelemetryInput
        {
            VesselId = "v_nan",
            VesselName = "Signal Probe",
            Situation = "ORBITING",
            IsConnected = true,
            IsConnectedHome = true,
            SignalLevel = 4,
            SignalStrength = double.NaN,
            InFlight = true,
            UnscaledTimeSec = 1.0
        }, out TelemetrySnapshot snap);

        Assert.Empty(events);
        Assert.Equal(CommNetState.NoSignal, snap.CommNetState);
        Assert.Equal(0.0, snap.SignalStrength);
    }

    [Fact]
    public void FlightTelemetryEvaluator_InFlightFalseTransition_ResetsAirborneStateAcrossScenes()
    {
        var evaluator = new FlightTelemetryEvaluator();

        // 1. Airborne baseline & active flight
        evaluator.Evaluate(new VesselTelemetryInput
        {
            VesselId = "v_scene",
            VesselName = "Hopper",
            Situation = "FLYING",
            AltitudeM = 5000,
            InFlight = true,
            UnscaledTimeSec = 1.0
        }, out _);

        // 2. Exit flight scene (Tracking Station / Space Center)
        var exitEvents = evaluator.Evaluate(new VesselTelemetryInput
        {
            VesselId = "v_scene",
            InFlight = false,
            UnscaledTimeSec = 2.0
        }, out TelemetrySnapshot offSnap);
        Assert.Empty(exitEvents);
        Assert.False(offSnap.InFlight);

        // 3. Re-enter flight scene with same VesselId already LANDED -> must NOT fire spurious Landing
        var reenterEvents = evaluator.Evaluate(new VesselTelemetryInput
        {
            VesselId = "v_scene",
            VesselName = "Hopper",
            Situation = "LANDED",
            AltitudeM = 70,
            InFlight = true,
            UnscaledTimeSec = 3.0
        }, out _);
        Assert.DoesNotContain(reenterEvents, e => e.EventType == FlightEventType.Landing);
    }

    [Fact]
    public void CrashAnomalyFilter_IgnoresFarDiscardedBoosterGroundCrash()
    {
        var filter = new CrashAnomalyFilter();
        filter.RecordIntentionalSeparation(10.0);

        bool triggered = filter.TryClassify(
            CrashSignalKind.GroundOrPartCrash,
            originOnActiveVessel: false,
            otherMatchesActiveVessel: false,
            distanceToActiveMeters: 2400.0,
            activeAltitudeMeters: 4200.0,
            originPartLabel: "FL-T800 Fuel Tank",
            otherLabel: "Kerbin",
            hasSurvivingCrew: true,
            unscaledTimeSec: 32.0,
            out string details);

        Assert.False(triggered);
        Assert.Equal(string.Empty, details);
    }

    [Fact]
    public void CrashAnomalyFilter_DetectsSeparatedBoosterCollidingWithCapsuleAndExplodingWhileCrewSurvives()
    {
        var filter = new CrashAnomalyFilter();
        filter.RecordIntentionalSeparation(10.0);

        bool collisionTriggered = filter.TryClassify(
            CrashSignalKind.PartCollision,
            originOnActiveVessel: false,
            otherMatchesActiveVessel: true,
            distanceToActiveMeters: 6.0,
            activeAltitudeMeters: 18500.0,
            originPartLabel: "Kickback SRB",
            otherLabel: "Mk1-3 Command Pod",
            hasSurvivingCrew: true,
            unscaledTimeSec: 10.4,
            out string collisionDetails);

        bool explosionTriggered = filter.TryClassify(
            CrashSignalKind.PartDied,
            originOnActiveVessel: false,
            otherMatchesActiveVessel: false,
            distanceToActiveMeters: 8.0,
            activeAltitudeMeters: 18600.0,
            originPartLabel: "Kickback SRB",
            otherLabel: string.Empty,
            hasSurvivingCrew: true,
            unscaledTimeSec: 10.5,
            out string explosionDetails);

        Assert.True(collisionTriggered);
        Assert.Contains("crew alive", collisionDetails, StringComparison.OrdinalIgnoreCase);
        Assert.True(explosionTriggered);
        Assert.Contains("collided and exploded", explosionDetails, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void CrashAnomalyFilter_SuppressesIntentionalStagingJointBreakButFlagsUnplannedBreak()
    {
        var filter = new CrashAnomalyFilter();
        filter.RecordIntentionalSeparation(20.0);

        bool intentional = filter.TryClassify(
            CrashSignalKind.JointBreak,
            originOnActiveVessel: true,
            otherMatchesActiveVessel: false,
            distanceToActiveMeters: 0.0,
            activeAltitudeMeters: 12000.0,
            originPartLabel: "TD-25 Decoupler",
            otherLabel: string.Empty,
            hasSurvivingCrew: true,
            unscaledTimeSec: 20.3,
            out _);

        bool unplanned = filter.TryClassify(
            CrashSignalKind.JointBreak,
            originOnActiveVessel: true,
            otherMatchesActiveVessel: false,
            distanceToActiveMeters: 0.0,
            activeAltitudeMeters: 15000.0,
            originPartLabel: "Wing Connector Type A",
            otherLabel: string.Empty,
            hasSurvivingCrew: true,
            unscaledTimeSec: 25.5,
            out string unplannedDetails);

        Assert.False(intentional);
        Assert.True(unplanned);
        Assert.Contains("Unplanned structural joint failure", unplannedDetails, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void CrashAnomalyFilter_FlagsOverheatAndFatalCrewLossAppropriately()
    {
        var filter = new CrashAnomalyFilter();

        bool overheat = filter.TryClassify(
            CrashSignalKind.Overheat,
            originOnActiveVessel: true,
            otherMatchesActiveVessel: false,
            distanceToActiveMeters: 0.0,
            activeAltitudeMeters: 34000.0,
            originPartLabel: "OX-4L Photovoltaic Panels",
            otherLabel: string.Empty,
            hasSurvivingCrew: true,
            unscaledTimeSec: 40.0,
            out string overheatDetails);

        bool fatal = filter.TryClassify(
            CrashSignalKind.CrewKilled,
            originOnActiveVessel: true,
            otherMatchesActiveVessel: false,
            distanceToActiveMeters: 0.0,
            activeAltitudeMeters: 150.0,
            originPartLabel: "Mk1 Command Pod",
            otherLabel: string.Empty,
            hasSurvivingCrew: false,
            unscaledTimeSec: 60.0,
            out string fatalDetails);

        Assert.True(overheat);
        Assert.Contains("Thermal overheat", overheatDetails, StringComparison.OrdinalIgnoreCase);
        Assert.True(fatal);
        Assert.Contains("Crew fatality", fatalDetails, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void BridgeUiSettings_RoundTripsSubtitlesToggleAndClampsValues()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "kmc_ui_settings_" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            string settingsPath = BridgeUiSettings.ResolveSettingsPath(tempDir);
            Assert.EndsWith(Path.Combine("GameData", "KerbalMissionControl", "PluginData", "settings.json"), settingsPath);

            var initial = new BridgeUiSettings
            {
                SubtitlesEnabled = false,
                Language = "DE",
                IdleChatterEnabled = false,
                ChatterFrequencySeconds = 500.0f,
                AmbienceEnabled = true,
                MasterVolume = 1.8f,
                VoiceVolume = -0.3f
            };
            initial.Save(settingsPath);

            BridgeUiSettings loaded = BridgeUiSettings.LoadOrDefault(settingsPath);
            Assert.False(loaded.SubtitlesEnabled);
            Assert.Equal("de", loaded.Language);
            Assert.False(loaded.IdleChatterEnabled);
            Assert.Equal(180.0f, loaded.ChatterFrequencySeconds);
            Assert.True(loaded.AmbienceEnabled);
            Assert.Equal(1.0f, loaded.MasterVolume);
            Assert.Equal(0.0f, loaded.VoiceVolume);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}
