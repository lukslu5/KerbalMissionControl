using System;
using System.Collections.Generic;
using CommNet;
using KspMissionControl.Bridge.Core;
using KspMissionControl.Contracts;
using UnityEngine;

namespace KspMissionControl.Bridge
{
    public sealed class TelemetryMonitor : IDisposable
    {
        private const float PollIntervalSeconds = 0.5f;
        private static readonly string[] FuelResourceNames =
        {
            "LiquidFuel",
            "Oxidizer",
            "SolidFuel",
            "MonoPropellant",
            "XenonGas"
        };

        private readonly LocalhostClient _client;
        private readonly FlightTelemetryEvaluator _evaluator = new FlightTelemetryEvaluator();
        private readonly CrashAnomalyFilter _crashFilter = new CrashAnomalyFilter();
        private readonly HashSet<string> _recentlyKilledCrew = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        private float _lastPollTime;
        private bool _subscribed;
        private bool _disposed;
        private TelemetrySnapshot _latestSnapshot = new TelemetrySnapshot();

        public TelemetryMonitor(LocalhostClient client)
        {
            _client = client;
            SubscribeEvents();
        }

        public float MasterVolume { get; set; } = 1.0f;
        public float VoiceVolume { get; set; } = 0.7f;

        public TelemetrySnapshot LatestSnapshot
        {
            get { return _latestSnapshot; }
        }

        public void Tick(float unscaledTime)
        {
            if (_disposed || _client == null)
            {
                return;
            }

            if (unscaledTime - _lastPollTime < PollIntervalSeconds)
            {
                return;
            }

            _lastPollTime = unscaledTime;

            try
            {
                VesselTelemetryInput input = CaptureActiveVesselInput(unscaledTime);
                TelemetrySnapshot snapshot;
                List<DetectedFlightEvent> derivedEvents = _evaluator.Evaluate(input, out snapshot);
                _latestSnapshot = snapshot;

                _client.PostTelemetryAsync(snapshot);

                for (int i = 0; i < derivedEvents.Count; i++)
                {
                    DetectedFlightEvent ev = derivedEvents[i];
                    SendEvent(ev.EventType, snapshot, ev.Details);
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[KspMissionControl] Telemetry poll warning: " + ex.Message);
            }
        }

        public void TriggerManualTest()
        {
            TelemetrySnapshot snapshot = _latestSnapshot ?? new TelemetrySnapshot();
            SendEvent(FlightEventType.ManualTest, snapshot, "Manual radio test triggered from KSP UI");
        }

        private VesselTelemetryInput CaptureActiveVesselInput(float unscaledTime)
        {
            bool isPaused = (PauseMenu.exists && PauseMenu.isOpen) || FlightDriver.Pause;
            Vessel vessel = HighLogic.LoadedSceneIsFlight ? FlightGlobals.ActiveVessel : null;
            if (vessel == null)
            {
                _recentlyKilledCrew.Clear();
                return new VesselTelemetryInput
                {
                    InFlight = false,
                    IsPaused = isPaused,
                    MasterVolume = MasterVolume,
                    VoiceVolume = VoiceVolume,
                    UnscaledTimeSec = unscaledTime
                };
            }

            List<string> crewNames = new List<string>();
            List<ProtoCrewMember> crew = vessel.GetVesselCrew();
            if (crew != null)
            {
                for (int i = 0; i < crew.Count; i++)
                {
                    ProtoCrewMember member = crew[i];
                    if (member != null &&
                        !string.IsNullOrEmpty(member.name) &&
                        member.rosterStatus != ProtoCrewMember.RosterStatus.Dead &&
                        !_recentlyKilledCrew.Contains(member.name))
                    {
                        crewNames.Add(member.name);
                    }
                }
            }

            bool isProbe = vessel.vesselType == VesselType.Probe ||
                           vessel.vesselType == VesselType.Relay ||
                           vessel.vesselType == VesselType.Rover;
            bool isManned = crewNames.Count > 0 || !isProbe && vessel.vesselType == VesselType.EVA;

            bool inPlasma = false;
            bool isConnected = true;
            bool isConnectedHome = true;
            int signalLevel = 4;
            double signalStrength = 1.0;

            CommNetVessel comm = vessel.connection;
            if (comm != null)
            {
                inPlasma = comm.InPlasma;
                isConnected = comm.IsConnected;
                isConnectedHome = comm.IsConnectedHome;
                signalLevel = (int)comm.Signal;
                signalStrength = comm.SignalStrength;
            }

            bool hasPropellantTank;
            double fuelFraction = ReadFuelFraction(vessel, out hasPropellantTank);
            bool anyEngineActive = CheckAnyEngineActive(vessel);

            return new VesselTelemetryInput
            {
                VesselId = vessel.id.ToString(),
                VesselName = vessel.vesselName ?? string.Empty,
                BodyName = vessel.mainBody != null ? vessel.mainBody.bodyName : "Kerbin",
                Situation = vessel.situation.ToString(),
                AltitudeM = vessel.altitude,
                SpeedMps = vessel.srfSpeed,
                OrbitalSpeedMps = vessel.obt_speed,
                VerticalSpeedMps = vessel.verticalSpeed,
                GeeForce = vessel.geeForce,
                DynamicPressureKpa = vessel.dynamicPressurekPa,
                FuelFraction = fuelFraction,
                HasPropellantTank = hasPropellantTank,
                IsManned = isManned,
                CrewNames = crewNames,
                InPlasma = inPlasma,
                IsConnected = isConnected,
                IsConnectedHome = isConnectedHome,
                SignalLevel = signalLevel,
                SignalStrength = signalStrength,
                AnyEngineActive = anyEngineActive,
                IsPaused = isPaused,
                InFlight = true,
                MasterVolume = MasterVolume,
                VoiceVolume = VoiceVolume,
                UnscaledTimeSec = unscaledTime
            };
        }

        private static double ReadFuelFraction(Vessel vessel, out bool hasPropellantTank)
        {
            hasPropellantTank = false;
            if (vessel == null || PartResourceLibrary.Instance == null)
            {
                return 1.0;
            }

            double totalAmount = 0.0;
            double totalMax = 0.0;

            for (int i = 0; i < FuelResourceNames.Length; i++)
            {
                PartResourceDefinition def = PartResourceLibrary.Instance.GetDefinition(FuelResourceNames[i]);
                if (def == null)
                {
                    continue;
                }

                double amount;
                double maxAmount;
                vessel.GetConnectedResourceTotals(def.id, out amount, out maxAmount, true);
                if (maxAmount > 0.0001)
                {
                    hasPropellantTank = true;
                    totalAmount += amount;
                    totalMax += maxAmount;
                }
            }

            return FlightTelemetryEvaluator.ComputeFuelFraction(totalAmount, totalMax);
        }

        private static bool CheckAnyEngineActive(Vessel vessel)
        {
            if (vessel == null || vessel.Parts == null)
            {
                return false;
            }

            for (int i = 0; i < vessel.Parts.Count; i++)
            {
                Part part = vessel.Parts[i];
                if (part == null || part.Modules == null)
                {
                    continue;
                }

                for (int j = 0; j < part.Modules.Count; j++)
                {
                    ModuleEngines engine = part.Modules[j] as ModuleEngines;
                    if (engine != null && engine.EngineIgnited && !engine.flameout && !engine.engineShutdown && engine.currentThrottle > 0.01f)
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        private void SendEvent(FlightEventType eventType, TelemetrySnapshot snapshot, string details)
        {
            if (_disposed || _client == null || eventType == FlightEventType.None)
            {
                return;
            }

            var req = new FlightEventRequest
            {
                EventType = eventType,
                TelemetrySnapshot = snapshot ?? _latestSnapshot ?? new TelemetrySnapshot(),
                Details = details ?? string.Empty
            };

            _client.PostEventAsync(req);
        }

        private void SubscribeEvents()
        {
            if (_subscribed)
            {
                return;
            }

            GameEvents.onLaunch.Add(OnLaunch);
            GameEvents.onStageActivate.Add(OnStageActivate);
            GameEvents.onStageSeparation.Add(OnStageSeparation);
            GameEvents.onVesselSituationChange.Add(OnVesselSituationChange);
            GameEvents.onVesselControlStateChange.Add(OnVesselControlStateChange);
            GameEvents.onVesselSOIChanged.Add(OnVesselSoiChanged);
            GameEvents.onVesselOrbitClosed.Add(OnVesselOrbitClosed);
            GameEvents.onVesselOrbitEscaped.Add(OnVesselOrbitEscaped);
            GameEvents.onVesselRecovered.Add(OnVesselRecovered);
            GameEvents.onCrash.Add(OnCrash);
            GameEvents.onCrashSplashdown.Add(OnCrashSplashdown);
            GameEvents.onCollision.Add(OnCollision);
            GameEvents.onOverheat.Add(OnOverheat);
            GameEvents.onSplashDamage.Add(OnSplashDamage);
            GameEvents.onJointBreak.Add(OnJointBreak);
            GameEvents.onPartDie.Add(OnPartDie);
            GameEvents.onCrewKilled.Add(OnCrewKilled);
            GameEvents.onPartDeCouple.Add(OnPartDecouple);
            GameEvents.onPartUndock.Add(OnPartUndock);
            GameEvents.onEngineActiveChange.Add(OnEngineActiveChange);
            GameEvents.onPartResourceEmptyNonempty.Add(OnPartResourceEmptyNonempty);
            GameEvents.onDockingComplete.Add(OnDockingComplete);
            GameEvents.onUndock.Add(OnUndock);
            GameEvents.onCrewOnEva.Add(OnCrewOnEva);
            GameEvents.onCrewBoardVessel.Add(OnCrewBoardVessel);
            GameEvents.OnTriggeredDataTransmission.Add(OnTriggeredDataTransmission);
            GameEvents.OnScienceRecieved.Add(OnScienceReceived);
            GameEvents.onGamePause.Add(OnGamePause);
            GameEvents.onGameUnpause.Add(OnGameUnpause);
            GameEvents.onVesselChange.Add(OnVesselChange);
            _subscribed = true;
        }

        private void UnsubscribeEvents()
        {
            if (!_subscribed)
            {
                return;
            }

            GameEvents.onLaunch.Remove(OnLaunch);
            GameEvents.onStageActivate.Remove(OnStageActivate);
            GameEvents.onStageSeparation.Remove(OnStageSeparation);
            GameEvents.onVesselSituationChange.Remove(OnVesselSituationChange);
            GameEvents.onVesselControlStateChange.Remove(OnVesselControlStateChange);
            GameEvents.onVesselSOIChanged.Remove(OnVesselSoiChanged);
            GameEvents.onVesselOrbitClosed.Remove(OnVesselOrbitClosed);
            GameEvents.onVesselOrbitEscaped.Remove(OnVesselOrbitEscaped);
            GameEvents.onVesselRecovered.Remove(OnVesselRecovered);
            GameEvents.onCrash.Remove(OnCrash);
            GameEvents.onCrashSplashdown.Remove(OnCrashSplashdown);
            GameEvents.onCollision.Remove(OnCollision);
            GameEvents.onOverheat.Remove(OnOverheat);
            GameEvents.onSplashDamage.Remove(OnSplashDamage);
            GameEvents.onJointBreak.Remove(OnJointBreak);
            GameEvents.onPartDie.Remove(OnPartDie);
            GameEvents.onCrewKilled.Remove(OnCrewKilled);
            GameEvents.onPartDeCouple.Remove(OnPartDecouple);
            GameEvents.onPartUndock.Remove(OnPartUndock);
            GameEvents.onEngineActiveChange.Remove(OnEngineActiveChange);
            GameEvents.onPartResourceEmptyNonempty.Remove(OnPartResourceEmptyNonempty);
            GameEvents.onDockingComplete.Remove(OnDockingComplete);
            GameEvents.onUndock.Remove(OnUndock);
            GameEvents.onCrewOnEva.Remove(OnCrewOnEva);
            GameEvents.onCrewBoardVessel.Remove(OnCrewBoardVessel);
            GameEvents.OnTriggeredDataTransmission.Remove(OnTriggeredDataTransmission);
            GameEvents.OnScienceRecieved.Remove(OnScienceReceived);
            GameEvents.onGamePause.Remove(OnGamePause);
            GameEvents.onGameUnpause.Remove(OnGameUnpause);
            GameEvents.onVesselChange.Remove(OnVesselChange);
            _subscribed = false;
        }

        private TelemetrySnapshot CaptureAndForwardImmediate()
        {
            try
            {
                VesselTelemetryInput input = CaptureActiveVesselInput(Time.unscaledTime);
                TelemetrySnapshot snapshot;
                List<DetectedFlightEvent> derivedEvents = _evaluator.Evaluate(input, out snapshot);
                _latestSnapshot = snapshot;

                if (derivedEvents != null)
                {
                    for (int i = 0; i < derivedEvents.Count; i++)
                    {
                        DetectedFlightEvent ev = derivedEvents[i];
                        SendEvent(ev.EventType, snapshot, ev.Details);
                    }
                }

                return snapshot;
            }
            catch
            {
                return _latestSnapshot ?? new TelemetrySnapshot();
            }
        }

        private void OnLaunch(EventReport report)
        {
            SendEvent(FlightEventType.Launch, CaptureAndForwardImmediate(), report != null ? report.msg : "Launch");
        }

        private void OnStageActivate(int stage)
        {
            if (!HighLogic.LoadedSceneIsFlight || FlightGlobals.ActiveVessel == null)
            {
                return;
            }

            if (FlightGlobals.ActiveVessel.situation == Vessel.Situations.PRELAUNCH)
            {
                return;
            }

            _crashFilter.RecordIntentionalSeparation(Time.unscaledTime);
            SendEvent(FlightEventType.StageSeparation, CaptureAndForwardImmediate(), "Stage " + stage);
        }

        private void OnStageSeparation(EventReport report)
        {
            _crashFilter.RecordIntentionalSeparation(Time.unscaledTime);
            SendEvent(FlightEventType.StageSeparation, CaptureAndForwardImmediate(), report != null ? report.msg : "Stage separation");
        }

        private void OnPartDecouple(Part part)
        {
            if (part != null && part.vessel == FlightGlobals.ActiveVessel)
            {
                _crashFilter.RecordIntentionalSeparation(Time.unscaledTime);
            }
        }

        private void OnPartUndock(Part part)
        {
            if (part != null && part.vessel == FlightGlobals.ActiveVessel)
            {
                _crashFilter.RecordIntentionalSeparation(Time.unscaledTime);
            }
        }

        private void OnVesselSituationChange(GameEvents.HostedFromToAction<Vessel, Vessel.Situations> data)
        {
            if (data.host == null || data.host != FlightGlobals.ActiveVessel)
            {
                return;
            }

            TelemetrySnapshot snapshot = CaptureAndForwardImmediate();
            if (data.to == Vessel.Situations.ORBITING &&
                (data.from == Vessel.Situations.SUB_ORBITAL || data.from == Vessel.Situations.FLYING))
            {
                SendEvent(FlightEventType.OrbitAchieved, snapshot, "Entered orbit around " + snapshot.BodyName);
            }
            else if (data.to == Vessel.Situations.ESCAPING)
            {
                SendEvent(FlightEventType.OrbitEscaped, snapshot, "Escape trajectory from " + snapshot.BodyName);
            }
        }

        private void OnVesselControlStateChange(Vessel vessel, bool hasControl)
        {
            if (vessel == null || vessel != FlightGlobals.ActiveVessel)
            {
                return;
            }

            _client.PostTelemetryAsync(CaptureAndForwardImmediate());
        }

        private void OnVesselSoiChanged(GameEvents.HostedFromToAction<Vessel, CelestialBody> data)
        {
            if (data.host == null || data.host != FlightGlobals.ActiveVessel)
            {
                return;
            }

            string targetBody = data.to != null ? data.to.bodyName : "unknown";
            SendEvent(FlightEventType.SoiChanged, CaptureAndForwardImmediate(), "Entered SOI of " + targetBody);
        }

        private void OnVesselOrbitClosed(Vessel vessel)
        {
            if (vessel == null || vessel != FlightGlobals.ActiveVessel)
            {
                return;
            }

            TelemetrySnapshot snapshot = CaptureAndForwardImmediate();
            SendEvent(FlightEventType.OrbitAchieved, snapshot, "Closed orbit around " + snapshot.BodyName);
        }

        private void OnVesselOrbitEscaped(Vessel vessel)
        {
            if (vessel == null || vessel != FlightGlobals.ActiveVessel)
            {
                return;
            }

            TelemetrySnapshot snapshot = CaptureAndForwardImmediate();
            SendEvent(FlightEventType.OrbitEscaped, snapshot, "Escaped SOI of " + snapshot.BodyName);
        }

        private void OnVesselRecovered(ProtoVessel proto, bool quick)
        {
            string name = proto != null ? proto.vesselName : string.Empty;
            SendEvent(FlightEventType.Recovery, CaptureAndForwardImmediate(), "Vessel recovered: " + name);
        }

        private void OnCrash(EventReport report)
        {
            HandleAnomalyReport(
                CrashSignalKind.GroundOrPartCrash,
                report != null ? report.origin : null,
                report != null ? report.other : null,
                report != null ? report.msg : "Vehicle impact");
        }

        private void OnCrashSplashdown(EventReport report)
        {
            HandleAnomalyReport(
                CrashSignalKind.WaterCrash,
                report != null ? report.origin : null,
                report != null ? report.other : null,
                report != null ? report.msg : "Hard splashdown");
        }

        private void OnCollision(EventReport report)
        {
            HandleAnomalyReport(
                CrashSignalKind.PartCollision,
                report != null ? report.origin : null,
                report != null ? report.other : null,
                report != null ? report.msg : "Part collision");
        }

        private void OnOverheat(EventReport report)
        {
            HandleAnomalyReport(
                CrashSignalKind.Overheat,
                report != null ? report.origin : null,
                report != null ? report.other : null,
                report != null ? report.msg : "Part overheated");
        }

        private void OnSplashDamage(EventReport report)
        {
            HandleAnomalyReport(
                CrashSignalKind.SplashDamage,
                report != null ? report.origin : null,
                report != null ? report.other : null,
                report != null ? report.msg : "Exhaust blast damage");
        }

        private void OnJointBreak(EventReport report)
        {
            HandleAnomalyReport(
                CrashSignalKind.JointBreak,
                report != null ? report.origin : null,
                report != null ? report.other : null,
                report != null ? report.msg : "Structural joint break");
        }

        private void OnPartDie(Part part)
        {
            if (part == null)
            {
                return;
            }

            string label = GetPartLabel(part, part.partName);
            HandleAnomalyReport(CrashSignalKind.PartDied, part, null, label);
        }

        private void OnCrewKilled(EventReport report)
        {
            if (report != null && !string.IsNullOrEmpty(report.sender))
            {
                _recentlyKilledCrew.Add(report.sender.Trim());
            }

            HandleAnomalyReport(
                CrashSignalKind.CrewKilled,
                report != null ? report.origin : null,
                report != null ? report.other : null,
                report != null && !string.IsNullOrEmpty(report.sender) ? report.sender : "Crew fatality");
        }

        private void HandleAnomalyReport(CrashSignalKind kind, Part origin, string otherName, string fallbackMsg)
        {
            if (!HighLogic.LoadedSceneIsFlight)
            {
                return;
            }

            Vessel active = FlightGlobals.ActiveVessel;
            if (active == null)
            {
                return;
            }

            bool originOnActive = origin != null && origin.vessel == active;
            bool otherMatchesActive = DoesVesselContainPartLabel(active, otherName);
            double dist = ComputeDistanceMeters(origin, active);
            string partLabel = GetPartLabel(origin, fallbackMsg);

            TelemetrySnapshot snapshot = CaptureAndForwardImmediate();
            bool hasSurvivingCrew = snapshot != null && snapshot.IsManned && snapshot.CrewNames != null && snapshot.CrewNames.Count > 0;
            double activeAlt = snapshot != null ? snapshot.AltitudeM : active.altitude;

            string details;
            if (_crashFilter.TryClassify(
                kind,
                originOnActive,
                otherMatchesActive,
                dist,
                activeAlt,
                partLabel,
                otherName,
                hasSurvivingCrew,
                Time.unscaledTime,
                out details))
            {
                SendEvent(FlightEventType.Crash, snapshot, details);
            }
        }

        private static string GetPartLabel(Part part, string fallback)
        {
            if (part != null)
            {
                if (part.partInfo != null && !string.IsNullOrEmpty(part.partInfo.title))
                {
                    return part.partInfo.title;
                }

                if (!string.IsNullOrEmpty(part.partName))
                {
                    return part.partName;
                }
            }

            return string.IsNullOrEmpty(fallback) ? "vehicle part" : fallback;
        }

        private static bool DoesVesselContainPartLabel(Vessel active, string otherName)
        {
            if (active == null || string.IsNullOrEmpty(otherName))
            {
                return false;
            }

            string needle = otherName.Trim();
            if (!string.IsNullOrEmpty(active.vesselName) &&
                needle.IndexOf(active.vesselName, StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }

            if (active.Parts == null)
            {
                return false;
            }

            for (int i = 0; i < active.Parts.Count; i++)
            {
                Part p = active.Parts[i];
                if (p == null)
                {
                    continue;
                }

                string title = p.partInfo != null ? p.partInfo.title : null;
                if (!string.IsNullOrEmpty(title) && needle.IndexOf(title, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return true;
                }

                if (!string.IsNullOrEmpty(p.partName) && needle.IndexOf(p.partName, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return true;
                }
            }

            return false;
        }

        private static double ComputeDistanceMeters(Part part, Vessel active)
        {
            if (part == null || active == null)
            {
                return double.MaxValue;
            }

            if (part.vessel == active)
            {
                return 0.0;
            }

            return Vector3d.Distance(part.transform.position, active.transform.position);
        }

        private void OnEngineActiveChange(ModuleEngines engine)
        {
            if (engine == null || engine.part == null || engine.part.vessel != FlightGlobals.ActiveVessel)
            {
                return;
            }

            _client.PostTelemetryAsync(CaptureAndForwardImmediate());
        }

        private void OnPartResourceEmptyNonempty(PartResource resource)
        {
            if (resource == null || resource.part == null || resource.part.vessel != FlightGlobals.ActiveVessel)
            {
                return;
            }

            _client.PostTelemetryAsync(CaptureAndForwardImmediate());
        }

        private void OnDockingComplete(GameEvents.FromToAction<Part, Part> data)
        {
            SendEvent(FlightEventType.Docking, CaptureAndForwardImmediate(), "Hard dock confirmed");
        }

        private void OnUndock(EventReport report)
        {
            _crashFilter.RecordIntentionalSeparation(Time.unscaledTime);
            SendEvent(FlightEventType.Undocking, CaptureAndForwardImmediate(), report != null ? report.msg : "Undocking complete");
        }

        private void OnCrewOnEva(GameEvents.FromToAction<Part, Part> data)
        {
            SendEvent(FlightEventType.Eva, CaptureAndForwardImmediate(), "Crew EVA egress");
        }

        private void OnCrewBoardVessel(GameEvents.FromToAction<Part, Part> data)
        {
            SendEvent(FlightEventType.BoardVessel, CaptureAndForwardImmediate(), "Crew boarded vessel");
        }

        private void OnTriggeredDataTransmission(ScienceData data, Vessel vessel, bool aborted)
        {
            if (aborted)
            {
                return;
            }

            string title = data != null ? data.title : "Science telemetry";
            SendEvent(FlightEventType.ScienceTransmission, CaptureAndForwardImmediate(), title);
        }

        private void OnScienceReceived(float science, ScienceSubject subject, ProtoVessel vessel, bool reverseEngineered)
        {
            if (science <= 0.0f)
            {
                return;
            }

            string title = subject != null ? subject.title : "Science received";
            SendEvent(FlightEventType.ScienceTransmission, CaptureAndForwardImmediate(), title);
        }

        private void OnGamePause()
        {
            TelemetrySnapshot snapshot = CaptureAndForwardImmediate();
            snapshot.IsPaused = true;
            _latestSnapshot = snapshot;
            _client.PostTelemetryAsync(snapshot);
        }

        private void OnGameUnpause()
        {
            TelemetrySnapshot snapshot = CaptureAndForwardImmediate();
            snapshot.IsPaused = false;
            _latestSnapshot = snapshot;
            _client.PostTelemetryAsync(snapshot);
        }

        private void OnVesselChange(Vessel vessel)
        {
            _evaluator.Reset();
            _crashFilter.Reset();
            _recentlyKilledCrew.Clear();
            _client.PostTelemetryAsync(CaptureAndForwardImmediate());
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            UnsubscribeEvents();
        }
    }
}
