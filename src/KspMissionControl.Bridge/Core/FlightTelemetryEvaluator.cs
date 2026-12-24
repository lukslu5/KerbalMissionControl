#pragma warning disable CS8603, CS8618, CS8625
using System;
using System.Collections.Generic;
using KspMissionControl.Contracts;

namespace KspMissionControl.Bridge.Core
{
    public sealed class VesselTelemetryInput
    {
        public string VesselId { get; set; } = string.Empty;
        public string VesselName { get; set; } = string.Empty;
        public string BodyName { get; set; } = "Kerbin";
        public string Situation { get; set; } = "PRELAUNCH";
        public double AltitudeM { get; set; }
        public double SpeedMps { get; set; }
        public double OrbitalSpeedMps { get; set; }
        public double VerticalSpeedMps { get; set; }
        public double GeeForce { get; set; }
        public double DynamicPressureKpa { get; set; }
        public double FuelFraction { get; set; } = 1.0;
        public bool HasPropellantTank { get; set; }
        public bool IsManned { get; set; }
        public List<string> CrewNames { get; set; } = new List<string>();
        public bool InPlasma { get; set; }
        public bool IsConnected { get; set; } = true;
        public bool IsConnectedHome { get; set; } = true;
        public int SignalLevel { get; set; } = 4;
        public double SignalStrength { get; set; } = 1.0;
        public bool AnyEngineActive { get; set; }
        public bool IsPaused { get; set; }
        public bool InFlight { get; set; }
        public float MasterVolume { get; set; } = 1.0f;
        public float VoiceVolume { get; set; } = 0.7f;
        public double UnscaledTimeSec { get; set; }
    }

    public sealed class DetectedFlightEvent
    {
        public FlightEventType EventType { get; set; }
        public string Details { get; set; }
    }

    public sealed class FlightTelemetryEvaluator
    {
        public const double MaxQMinThresholdKpa = 12.0;
        public const double MaxQDropDeltaKpa = 1.5;
        public const double LowFuelTriggerThreshold = 0.10;
        public const double LowFuelResetThreshold = 0.20;
        public const double HardReentryMinGee = 4.5;
        public const double HardReentryMinDynamicPressureKpa = 15.0;
        public const double ReentryCooldownSeconds = 15.0;
        public const double MecoMinAltitudeM = 20000.0;
        public const double MecoCooldownSeconds = 12.0;

        private bool _hasActiveVessel;
        private string _activeVesselId = null;
        private string _prevSituation = string.Empty;
        private bool _wasAirborne;
        private bool _wasInPlasma;
        private bool _wasEngineActive;
        private bool _maxQFiredThisAscent;
        private double _peakQThisAscent;
        private bool _lowFuelActive;
        private bool _hasSeenFuelAboveThreshold;
        private double _lastHardReentryTime = -1000.0;
        private double _lastMecoTime = -1000.0;

        public void Reset()
        {
            _hasActiveVessel = false;
            _activeVesselId = null;
            _prevSituation = string.Empty;
            _wasAirborne = false;
            _wasInPlasma = false;
            _wasEngineActive = false;
            _maxQFiredThisAscent = false;
            _peakQThisAscent = 0.0;
            _lowFuelActive = false;
            _hasSeenFuelAboveThreshold = false;
            _lastHardReentryTime = -1000.0;
            _lastMecoTime = -1000.0;
        }

        public static CommNetState ResolveCommNetState(
            bool inPlasma,
            bool isConnected,
            bool isConnectedHome,
            int signalLevel,
            double signalStrength)
        {
            if (inPlasma)
            {
                return CommNetState.PlasmaBlackout;
            }

            double finiteSignal = BridgeJsonSerializer.SanitizeDouble(signalStrength, 0.0);
            if (!isConnected || !isConnectedHome || signalLevel <= 0 || finiteSignal <= 0.0)
            {
                return CommNetState.NoSignal;
            }

            if (signalLevel <= 2 || finiteSignal < 0.45)
            {
                return CommNetState.Orange;
            }

            return CommNetState.Green;
        }

        public static double ComputeFuelFraction(double totalAmount, double totalMaxAmount)
        {
            double amount = BridgeJsonSerializer.SanitizeDouble(totalAmount, 0.0);
            double maxAmount = BridgeJsonSerializer.SanitizeDouble(totalMaxAmount, 0.0);
            if (maxAmount <= 0.0001)
            {
                return 1.0;
            }

            return BridgeJsonSerializer.Clamp01(amount / maxAmount);
        }

        public List<DetectedFlightEvent> Evaluate(VesselTelemetryInput input, out TelemetrySnapshot snapshot)
        {
            var events = new List<DetectedFlightEvent>();

            if (input == null || !input.InFlight)
            {
                Reset();
                snapshot = new TelemetrySnapshot
                {
                    InFlight = false,
                    IsPaused = input != null && input.IsPaused,
                    MasterVolume = input != null ? BridgeJsonSerializer.Clamp01(BridgeJsonSerializer.SanitizeFloat(input.MasterVolume, 1.0f)) : 1.0f,
                    VoiceVolume = input != null ? BridgeJsonSerializer.Clamp01(BridgeJsonSerializer.SanitizeFloat(input.VoiceVolume, 0.7f)) : 0.7f,
                    TimestampUtc = DateTime.UtcNow
                };
                return events;
            }

            CommNetState commNet = ResolveCommNetState(
                input.InPlasma,
                input.IsConnected,
                input.IsConnectedHome,
                input.SignalLevel,
                input.SignalStrength);

            snapshot = BridgeJsonSerializer.SanitizeTelemetry(new TelemetrySnapshot
            {
                VesselName = input.VesselName ?? string.Empty,
                BodyName = string.IsNullOrEmpty(input.BodyName) ? "Kerbin" : input.BodyName,
                Situation = string.IsNullOrEmpty(input.Situation) ? "FLYING" : input.Situation,
                AltitudeM = input.AltitudeM,
                SpeedMps = input.SpeedMps,
                OrbitalSpeedMps = input.OrbitalSpeedMps,
                GeeForce = input.GeeForce,
                DynamicPressureKpa = input.DynamicPressureKpa,
                FuelFraction = input.FuelFraction,
                IsManned = input.IsManned,
                CrewNames = input.CrewNames != null ? new List<string>(input.CrewNames) : new List<string>(),
                CommNetState = commNet,
                SignalStrength = commNet == CommNetState.NoSignal ? 0.0 : input.SignalStrength,
                InPlasma = input.InPlasma,
                MasterVolume = input.MasterVolume,
                VoiceVolume = input.VoiceVolume,
                IsPaused = input.IsPaused,
                InFlight = true,
                TimestampUtc = DateTime.UtcNow
            });

            string vesselKey = input.VesselId ?? string.Empty;
            if (!_hasActiveVessel || !string.Equals(_activeVesselId, vesselKey, StringComparison.Ordinal))
            {
                _hasActiveVessel = true;
                _activeVesselId = vesselKey;
                _prevSituation = snapshot.Situation;
                _wasAirborne = IsAirborneSituation(snapshot.Situation);
                _wasInPlasma = input.InPlasma;
                _wasEngineActive = input.AnyEngineActive;
                _maxQFiredThisAscent = false;
                _peakQThisAscent = 0.0;
                _lowFuelActive = false;
                _hasSeenFuelAboveThreshold = input.HasPropellantTank && snapshot.FuelFraction >= LowFuelResetThreshold;
                return events;
            }

            if (input.IsPaused)
            {
                return events;
            }

            string situation = snapshot.Situation;
            bool isAirborne = IsAirborneSituation(situation);

            // 1. Liftoff: transition out of PRELAUNCH into airborne ascent
            if (string.Equals(_prevSituation, "PRELAUNCH", StringComparison.OrdinalIgnoreCase) && isAirborne)
            {
                _maxQFiredThisAscent = false;
                _peakQThisAscent = 0.0;
                events.Add(new DetectedFlightEvent
                {
                    EventType = FlightEventType.Liftoff,
                    Details = string.Format("{0} cleared pad on {1}", snapshot.VesselName, snapshot.BodyName)
                });
            }

            // 2. Reset ascent flags when back on surface
            if (string.Equals(situation, "PRELAUNCH", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(situation, "LANDED", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(situation, "SPLASHED", StringComparison.OrdinalIgnoreCase))
            {
                if (_wasAirborne)
                {
                    if (string.Equals(situation, "SPLASHED", StringComparison.OrdinalIgnoreCase))
                    {
                        events.Add(new DetectedFlightEvent
                        {
                            EventType = FlightEventType.Splashdown,
                            Details = string.Format("Splashdown on {0}", snapshot.BodyName)
                        });
                    }
                    else if (string.Equals(situation, "LANDED", StringComparison.OrdinalIgnoreCase))
                    {
                        events.Add(new DetectedFlightEvent
                        {
                            EventType = FlightEventType.Landing,
                            Details = string.Format("Touchdown on {0}", snapshot.BodyName)
                        });
                    }
                }

                _maxQFiredThisAscent = false;
                _peakQThisAscent = 0.0;
            }

            // 3. Max-Q: dynamic pressure rises >= 12 kPa and then drops by >= 1.5 kPa during ascent
            if (string.Equals(situation, "FLYING", StringComparison.OrdinalIgnoreCase) && input.VerticalSpeedMps > 0.0)
            {
                if (snapshot.DynamicPressureKpa > _peakQThisAscent)
                {
                    _peakQThisAscent = snapshot.DynamicPressureKpa;
                }
                else if (!_maxQFiredThisAscent &&
                         _peakQThisAscent >= MaxQMinThresholdKpa &&
                         (_peakQThisAscent - snapshot.DynamicPressureKpa) >= MaxQDropDeltaKpa)
                {
                    _maxQFiredThisAscent = true;
                    events.Add(new DetectedFlightEvent
                    {
                        EventType = FlightEventType.MaxQ,
                        Details = string.Format("Peak Q {0:F1} kPa at {1:F0} m", _peakQThisAscent, snapshot.AltitudeM)
                    });
                }
            }

            // 4. MECO: engines shut down at high altitude / suborbital/orbital transition after active burn
            if (_wasEngineActive && !input.AnyEngineActive &&
                snapshot.AltitudeM >= MecoMinAltitudeM &&
                (input.UnscaledTimeSec - _lastMecoTime) >= MecoCooldownSeconds &&
                (string.Equals(situation, "FLYING", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(situation, "SUB_ORBITAL", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(situation, "ORBITING", StringComparison.OrdinalIgnoreCase)))
            {
                _lastMecoTime = input.UnscaledTimeSec;
                events.Add(new DetectedFlightEvent
                {
                    EventType = FlightEventType.Meco,
                    Details = string.Format("Main engine cutoff at {0:F0} m, {1:F0} m/s", snapshot.AltitudeM, snapshot.OrbitalSpeedMps)
                });
            }

            // 5. Low fuel with hysteresis
            if (input.HasPropellantTank)
            {
                if (snapshot.FuelFraction >= LowFuelResetThreshold)
                {
                    _hasSeenFuelAboveThreshold = true;
                    _lowFuelActive = false;
                }
                else if (_hasSeenFuelAboveThreshold && !_lowFuelActive && snapshot.FuelFraction <= LowFuelTriggerThreshold)
                {
                    _lowFuelActive = true;
                    events.Add(new DetectedFlightEvent
                    {
                        EventType = FlightEventType.LowFuel,
                        Details = string.Format("Remaining propellant {0:F0}%", snapshot.FuelFraction * 100.0)
                    });
                }
            }

            // 6. Hard reentry: high G-load + significant dynamic pressure while descending
            if (string.Equals(situation, "FLYING", StringComparison.OrdinalIgnoreCase) &&
                input.VerticalSpeedMps < -40.0 &&
                snapshot.GeeForce >= HardReentryMinGee &&
                snapshot.DynamicPressureKpa >= HardReentryMinDynamicPressureKpa &&
                (input.UnscaledTimeSec - _lastHardReentryTime) >= ReentryCooldownSeconds)
            {
                _lastHardReentryTime = input.UnscaledTimeSec;
                events.Add(new DetectedFlightEvent
                {
                    EventType = FlightEventType.HardReentry,
                    Details = string.Format("Reentry load {0:F1} G, Q={1:F1} kPa", snapshot.GeeForce, snapshot.DynamicPressureKpa)
                });
            }

            // 7. Plasma Blackout transitions
            if (!_wasInPlasma && input.InPlasma)
            {
                events.Add(new DetectedFlightEvent
                {
                    EventType = FlightEventType.PlasmaBlackoutEnter,
                    Details = string.Format("Ionization blackout on {0} at {1:F0} m", snapshot.BodyName, snapshot.AltitudeM)
                });
            }
            else if (_wasInPlasma && !input.InPlasma)
            {
                events.Add(new DetectedFlightEvent
                {
                    EventType = FlightEventType.PlasmaBlackoutExit,
                    Details = string.Format("Telemetry signal re-acquired on {0}", snapshot.BodyName)
                });
            }

            _prevSituation = situation;
            _wasAirborne = isAirborne;
            _wasInPlasma = input.InPlasma;
            _wasEngineActive = input.AnyEngineActive;

            return events;
        }

        private static bool IsAirborneSituation(string situation)
        {
            return string.Equals(situation, "FLYING", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(situation, "SUB_ORBITAL", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(situation, "ORBITING", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(situation, "ESCAPING", StringComparison.OrdinalIgnoreCase);
        }
    }

    public enum CrashSignalKind
    {
        GroundOrPartCrash = 0,
        WaterCrash = 1,
        PartCollision = 2,
        Overheat = 3,
        SplashDamage = 4,
        JointBreak = 5,
        PartDied = 6,
        CrewKilled = 7
    }

    public sealed class CrashAnomalyFilter
    {
        public const double IntentionalSeparationGraceSeconds = 1.5;
        public const double RecentCollisionWindowSeconds = 3.0;
        public const double CloseCollisionExplosionRadiusMeters = 65.0;
        public const double CloseMidAirExplosionRadiusMeters = 45.0;
        public const double MidAirProximityMinAltitudeMeters = 120.0;

        private double _lastIntentionalSeparationTime = -1000.0;
        private double _lastActiveCollisionTime = -1000.0;

        public void RecordIntentionalSeparation(double unscaledTimeSec)
        {
            _lastIntentionalSeparationTime = unscaledTimeSec;
        }

        public void Reset()
        {
            _lastIntentionalSeparationTime = -1000.0;
            _lastActiveCollisionTime = -1000.0;
        }

        public bool TryClassify(
            CrashSignalKind kind,
            bool originOnActiveVessel,
            bool otherMatchesActiveVessel,
            double distanceToActiveMeters,
            double activeAltitudeMeters,
            string originPartLabel,
            string otherLabel,
            bool hasSurvivingCrew,
            double unscaledTimeSec,
            out string details)
        {
            string part = string.IsNullOrEmpty(originPartLabel) ? "vehicle structure" : originPartLabel.Trim();
            string other = string.IsNullOrEmpty(otherLabel) ? "detached debris" : otherLabel.Trim();
            string survivalSuffix = hasSurvivingCrew
                ? " (crew alive, checking hull)"
                : " (critical vehicle loss)";

            switch (kind)
            {
                case CrashSignalKind.PartCollision:
                    if (!originOnActiveVessel && !otherMatchesActiveVessel)
                    {
                        details = string.Empty;
                        return false;
                    }

                    _lastActiveCollisionTime = unscaledTimeSec;
                    details = string.Format("In-flight collision: {0} struck {1}{2}", part, other, survivalSuffix);
                    return true;

                case CrashSignalKind.Overheat:
                    if (!originOnActiveVessel &&
                        !(distanceToActiveMeters <= CloseMidAirExplosionRadiusMeters &&
                          activeAltitudeMeters >= MidAirProximityMinAltitudeMeters))
                    {
                        details = string.Empty;
                        return false;
                    }

                    details = string.Format("Thermal overheat explosion destroyed {0}{1}", part, survivalSuffix);
                    return true;

                case CrashSignalKind.SplashDamage:
                    if (!originOnActiveVessel)
                    {
                        details = string.Empty;
                        return false;
                    }

                    details = string.Format("Exhaust or blast damage on {0}{1}", part, survivalSuffix);
                    return true;

                case CrashSignalKind.JointBreak:
                    if (!originOnActiveVessel ||
                        (unscaledTimeSec - _lastIntentionalSeparationTime) <= IntentionalSeparationGraceSeconds)
                    {
                        details = string.Empty;
                        return false;
                    }

                    details = string.Format("Unplanned structural joint failure on {0}{1}", part, survivalSuffix);
                    return true;

                case CrashSignalKind.CrewKilled:
                    if (!originOnActiveVessel)
                    {
                        details = string.Empty;
                        return false;
                    }

                    details = string.Format("Crew fatality aboard active vessel ({0})", part);
                    return true;

                case CrashSignalKind.PartDied:
                case CrashSignalKind.GroundOrPartCrash:
                case CrashSignalKind.WaterCrash:
                    bool recentCollision = (unscaledTimeSec - _lastActiveCollisionTime) <= RecentCollisionWindowSeconds;
                    if (kind == CrashSignalKind.PartDied &&
                        !originOnActiveVessel &&
                        !otherMatchesActiveVessel &&
                        !recentCollision &&
                        (unscaledTimeSec - _lastIntentionalSeparationTime) <= 0.25)
                    {
                        details = string.Empty;
                        return false;
                    }

                    bool closeCollisionImpact = otherMatchesActiveVessel ||
                                                (recentCollision && distanceToActiveMeters <= CloseCollisionExplosionRadiusMeters);
                    bool closeMidAirExplosion = distanceToActiveMeters <= CloseMidAirExplosionRadiusMeters &&
                                                activeAltitudeMeters >= MidAirProximityMinAltitudeMeters;

                    if (!originOnActiveVessel && !closeCollisionImpact && !closeMidAirExplosion)
                    {
                        details = string.Empty;
                        return false;
                    }

                    if (closeCollisionImpact && !originOnActiveVessel)
                    {
                        details = string.Format("Detached stage/part ({0}) collided and exploded near hull{1}", part, survivalSuffix);
                    }
                    else if (closeMidAirExplosion && !originOnActiveVessel)
                    {
                        details = string.Format("Mid-air explosion of nearby stage ({0}){1}", part, survivalSuffix);
                    }
                    else if (kind == CrashSignalKind.WaterCrash)
                    {
                        details = string.Format("Hard splashdown impact on {0}{1}", part, survivalSuffix);
                    }
                    else
                    {
                        details = string.Format("Structural failure / explosion on {0}{1}", part, survivalSuffix);
                    }
                    return true;

                default:
                    details = string.Empty;
                    return false;
            }
        }
    }
}
