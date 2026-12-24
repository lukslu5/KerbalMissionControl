using System;

namespace KspMissionControl.Contracts
{
    public sealed class SubtitleItem
    {
        public long Id { get; set; }
        public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;
        public string Speaker { get; set; } = string.Empty;
        public SpeakerRole SpeakerRole { get; set; } = SpeakerRole.MissionControl;
        public DisplayLanguage DisplayLanguage { get; set; } = DisplayLanguage.En;
        public string TextDe { get; set; } = string.Empty;
        public string TextEn { get; set; } = string.Empty;
        public string TextDisplay { get; set; } = string.Empty;
        public string SpanishText { get; set; } = string.Empty;
        public FlightEventType EventType { get; set; } = FlightEventType.None;
        public CommNetState CommNetState { get; set; } = CommNetState.Green;
        public double DurationSec { get; set; }
        public bool IsProbePing { get; set; }
        public string AudioDeviceUsed { get; set; } = string.Empty;
    }
}
