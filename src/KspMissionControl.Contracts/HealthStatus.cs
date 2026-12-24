namespace KspMissionControl.Contracts
{
    public sealed class HealthStatus
    {
        public bool Ready { get; set; }
        public string LlmDevice { get; set; } = string.Empty;
        public string LlmModel { get; set; } = string.Empty;
        public bool LlmCacheHit { get; set; }
        public string TtsDevice { get; set; } = string.Empty;
        public string TtsFallbackReason { get; set; } = string.Empty;
        public string ActiveLanguage { get; set; } = "en";
        public long TotalTransmissions { get; set; }
        public bool AmbiencePlaying { get; set; }
        public long AmbienceFramesGenerated { get; set; }
    }
}
