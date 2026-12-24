namespace KspMissionControl.Contracts
{
    public sealed class FlightEventRequest
    {
        public FlightEventType EventType { get; set; } = FlightEventType.None;
        public TelemetrySnapshot TelemetrySnapshot { get; set; } = new TelemetrySnapshot();
        public string Details { get; set; } = string.Empty;
    }
}
