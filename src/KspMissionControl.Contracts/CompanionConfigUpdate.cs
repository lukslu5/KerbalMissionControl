namespace KspMissionControl.Contracts
{
    public sealed class CompanionConfigUpdate
    {
        public string Language { get; set; }
        public bool? IdleChatterEnabled { get; set; }
        public double? ChatterFrequencySeconds { get; set; }
        public bool? AmbienceEnabled { get; set; }
        public float? MasterVolume { get; set; }
        public float? VoiceVolume { get; set; }

        public DisplayLanguage GetDisplayLanguage(DisplayLanguage fallback = DisplayLanguage.En)
        {
            return DisplayLanguageExtensions.ParseOrDefault(Language, fallback);
        }
    }
}
