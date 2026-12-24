namespace KspMissionControl.Contracts
{
    public enum FlightEventType
    {
        None = 0,
        Launch = 1,
        Liftoff = 2,
        MaxQ = 3,
        StageSeparation = 4,
        Meco = 5,
        OrbitAchieved = 6,
        OrbitEscaped = 7,
        SoiChanged = 8,
        LowFuel = 9,
        HardReentry = 10,
        PlasmaBlackoutEnter = 11,
        PlasmaBlackoutExit = 12,
        Landing = 13,
        Splashdown = 14,
        Docking = 15,
        Undocking = 16,
        Eva = 17,
        BoardVessel = 18,
        ScienceTransmission = 19,
        Recovery = 20,
        Crash = 21,
        IdleChatter = 22,
        ProbeTelemetry = 23,
        ManualTest = 24
    }

    public enum CommNetState
    {
        Green = 0,
        Orange = 1,
        PlasmaBlackout = 2,
        NoSignal = 3
    }

    public enum DisplayLanguage
    {
        De = 0,
        En = 1
    }

    public enum SpeakerRole
    {
        MissionControl = 0,
        KerbalPilot = 1,
        KerbalEngineer = 2,
        KerbalScientist = 3,
        Probe = 4
    }
}
