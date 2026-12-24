using System.Collections.Generic;

namespace KspMissionControl.Contracts
{
    public sealed class ChatterPollResponse
    {
        public List<SubtitleItem> Items { get; set; } = new List<SubtitleItem>();
        public CommNetState CurrentCommNetState { get; set; } = CommNetState.Green;
        public bool AmbienceActive { get; set; }
    }
}
