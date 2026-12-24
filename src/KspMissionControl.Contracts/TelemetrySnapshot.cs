using System;
using System.Collections.Generic;

namespace KspMissionControl.Contracts
{
    public sealed class TelemetrySnapshot
    {
        public string VesselName { get; set; } = string.Empty;
        public string BodyName { get; set; } = "Kerbin";
        public string Situation { get; set; } = "PRELAUNCH";
        public double AltitudeM { get; set; }
        public double SpeedMps { get; set; }
        public double OrbitalSpeedMps { get; set; }
        public double GeeForce { get; set; }
        public double DynamicPressureKpa { get; set; }
        public double FuelFraction { get; set; } = 1.0;
        public bool IsManned { get; set; } = true;
        public List<string> CrewNames { get; set; } = new List<string>();
        public CommNetState CommNetState { get; set; } = CommNetState.Green;
        public double SignalStrength { get; set; } = 1.0;
        public bool InPlasma { get; set; }
        public float MasterVolume { get; set; } = 1.0f;
        public float VoiceVolume { get; set; } = 0.7f;
        public bool IsPaused { get; set; }
        public bool InFlight { get; set; }
        public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;
    }
}
