#pragma warning disable CS8603, CS8618, CS8625
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using KspMissionControl.Contracts;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Newtonsoft.Json.Serialization;

namespace KspMissionControl.Bridge.Core
{
    public static class BridgeJsonSerializer
    {
        private static readonly JsonSerializerSettings Settings = CreateSettings();

        private static JsonSerializerSettings CreateSettings()
        {
            var settings = new JsonSerializerSettings
            {
                ContractResolver = new CamelCasePropertyNamesContractResolver(),
                NullValueHandling = NullValueHandling.Ignore
            };
            settings.Converters.Add(new StringEnumConverter());
            return settings;
        }

        public static string Serialize<T>(T value)
        {
            return JsonConvert.SerializeObject(value, Settings);
        }

        public static T Deserialize<T>(string json)
        {
            if (string.IsNullOrEmpty(json))
            {
                return default(T);
            }

            return JsonConvert.DeserializeObject<T>(json, Settings);
        }

        public static TelemetrySnapshot SanitizeTelemetry(TelemetrySnapshot snapshot)
        {
            if (snapshot == null)
            {
                return new TelemetrySnapshot();
            }

            snapshot.VesselName = snapshot.VesselName ?? string.Empty;
            snapshot.BodyName = string.IsNullOrEmpty(snapshot.BodyName) ? "Kerbin" : snapshot.BodyName;
            snapshot.Situation = string.IsNullOrEmpty(snapshot.Situation) ? "PRELAUNCH" : snapshot.Situation;
            snapshot.AltitudeM = SanitizeDouble(snapshot.AltitudeM, 0.0);
            snapshot.SpeedMps = SanitizeDouble(snapshot.SpeedMps, 0.0);
            snapshot.OrbitalSpeedMps = SanitizeDouble(snapshot.OrbitalSpeedMps, 0.0);
            snapshot.GeeForce = SanitizeDouble(snapshot.GeeForce, 0.0);
            snapshot.DynamicPressureKpa = SanitizeDouble(snapshot.DynamicPressureKpa, 0.0);
            snapshot.FuelFraction = Clamp01(SanitizeDouble(snapshot.FuelFraction, 1.0));
            snapshot.SignalStrength = Clamp01(SanitizeDouble(snapshot.SignalStrength, 0.0));
            snapshot.MasterVolume = Clamp01(SanitizeFloat(snapshot.MasterVolume, 1.0f));
            snapshot.VoiceVolume = Clamp01(SanitizeFloat(snapshot.VoiceVolume, 0.7f));
            if (snapshot.CrewNames == null)
            {
                snapshot.CrewNames = new List<string>();
            }

            return snapshot;
        }

        public static double SanitizeDouble(double value, double fallback)
        {
            if (double.IsNaN(value) || double.IsInfinity(value))
            {
                return fallback;
            }

            return value;
        }

        public static float SanitizeFloat(float value, float fallback)
        {
            if (float.IsNaN(value) || float.IsInfinity(value))
            {
                return fallback;
            }

            return value;
        }

        public static double Clamp01(double value)
        {
            if (value < 0.0) return 0.0;
            if (value > 1.0) return 1.0;
            return value;
        }

        public static float Clamp01(float value)
        {
            if (value < 0.0f) return 0.0f;
            if (value > 1.0f) return 1.0f;
            return value;
        }
    }

    public sealed class BridgeUiSettings
    {
        public bool SubtitlesEnabled { get; set; } = true;
        public string Language { get; set; } = "en";
        public bool IdleChatterEnabled { get; set; } = true;
        public float ChatterFrequencySeconds { get; set; } = 28.0f;
        public bool AmbienceEnabled { get; set; } = true;
        public float MasterVolume { get; set; } = 1.0f;
        public float VoiceVolume { get; set; } = 0.7f;

        public static string ResolveSettingsPath(string kspRootPath)
        {
            string root = string.IsNullOrEmpty(kspRootPath) ? "." : kspRootPath;
            return Path.GetFullPath(Path.Combine(root, "GameData", "KerbalMissionControl", "PluginData", "settings.json"));
        }

        public static BridgeUiSettings LoadOrDefault(string filePath)
        {
            try
            {
                if (!string.IsNullOrEmpty(filePath) && File.Exists(filePath))
                {
                    string json = File.ReadAllText(filePath, Encoding.UTF8);
                    BridgeUiSettings loaded = BridgeJsonSerializer.Deserialize<BridgeUiSettings>(json);
                    if (loaded != null)
                    {
                        loaded.Sanitize();
                        return loaded;
                    }
                }
            }
            catch
            {
                // Return defaults on unreadable settings file.
            }

            return new BridgeUiSettings();
        }

        public void Save(string filePath)
        {
            if (string.IsNullOrEmpty(filePath))
            {
                return;
            }

            try
            {
                Sanitize();
                string dir = Path.GetDirectoryName(filePath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                string json = BridgeJsonSerializer.Serialize(this);
                File.WriteAllText(filePath, json, Encoding.UTF8);
            }
            catch
            {
                // Best-effort persistence; never disrupt gameplay.
            }
        }

        public void Sanitize()
        {
            DisplayLanguage parsed;
            if (!DisplayLanguageExtensions.TryParse(Language, out parsed))
            {
                parsed = DisplayLanguage.En;
            }
            Language = parsed.ToCode();

            float freq = BridgeJsonSerializer.SanitizeFloat(ChatterFrequencySeconds, 28.0f);
            if (freq < 15.0f) freq = 15.0f;
            if (freq > 180.0f) freq = 180.0f;
            ChatterFrequencySeconds = freq;

            MasterVolume = BridgeJsonSerializer.Clamp01(BridgeJsonSerializer.SanitizeFloat(MasterVolume, 1.0f));
            VoiceVolume = BridgeJsonSerializer.Clamp01(BridgeJsonSerializer.SanitizeFloat(VoiceVolume, 0.7f));
        }
    }
}
