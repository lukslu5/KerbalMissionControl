using System;

namespace KspMissionControl.Contracts
{
    public static class DisplayLanguageExtensions
    {
        public static string ToCode(this DisplayLanguage language)
        {
            return language == DisplayLanguage.De ? "de" : "en";
        }

        public static DisplayLanguage ParseOrDefault(string value, DisplayLanguage fallback = DisplayLanguage.En)
        {
            DisplayLanguage parsed;
            return TryParse(value, out parsed) ? parsed : fallback;
        }

        public static bool TryParse(string value, out DisplayLanguage language)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                language = DisplayLanguage.En;
                return false;
            }

            string normalized = value.Trim().ToLowerInvariant();
            if (normalized == "de" || normalized == "de-de" || normalized == "deutsch" || normalized == "german" || normalized == "0")
            {
                language = DisplayLanguage.De;
                return true;
            }

            if (normalized == "en" || normalized == "en-us" || normalized == "en-gb" || normalized == "english" || normalized == "englisch" || normalized == "1")
            {
                language = DisplayLanguage.En;
                return true;
            }

            language = DisplayLanguage.En;
            return false;
        }
    }
}
