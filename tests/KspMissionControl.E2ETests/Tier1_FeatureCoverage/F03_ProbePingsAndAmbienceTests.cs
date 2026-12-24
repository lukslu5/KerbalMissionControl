using KspMissionControl.E2ETests.Infrastructure;
using Xunit;

namespace KspMissionControl.E2ETests.Tier1_FeatureCoverage;

[Trait("Tier", "Tier1")]
[Trait("Feature", "F03")]
public sealed class F03_ProbePingsAndAmbienceTests
{
    [Fact]
    [Trait("Category", "SelfCheck")]
    public async Task T1_F03_ReferenceBeepsAndSstv_MatchNarrowbandProfile()
    {
        var refDir = TestEnvironment.RequireReferenceAudioDir();

        var beeps = await SpectralAnalyzer.AnalyzeFileAsync(Path.Combine(refDir, "beeps", "3beeps.ogg"));
        Assert.True(beeps.BandEnergy1kTo3k >= 0.65, $"3beeps 1-3kHz ratio={beeps.BandEnergy1kTo3k:P1}");
        Assert.True(beeps.BandEnergy300To3000 >= 0.75, $"3beeps 300-3000Hz ratio={beeps.BandEnergy300To3000:P1}");
        Assert.True(beeps.BandEnergyLt300 < 0.05);
        Assert.InRange(beeps.PeakFrequencyHz, 1100.0, 2800.0);

        var sstv = await SpectralAnalyzer.AnalyzeFileAsync(Path.Combine(refDir, "sstv", "sstv_01.ogg"));
        Assert.True(sstv.BandEnergy1kTo3k >= 0.90, $"sstv 1-3kHz ratio={sstv.BandEnergy1kTo3k:P1}");
        Assert.True(sstv.BandEnergyLt300 < 0.02);
        Assert.InRange(sstv.PeakFrequencyHz, 1100.0, 2800.0);
    }

    [Fact]
    [Trait("Category", "SelfCheck")]
    public async Task T1_F03_ReferenceAmbience_DominatedBySub300Hz()
    {
        var refDir = TestEnvironment.RequireReferenceAudioDir();
        var ambience = await SpectralAnalyzer.AnalyzeFileAsync(
            Path.Combine(refDir, "AAE", "background", "ch0cchi__alien-ship-idle.ogg"));

        Assert.True(ambience.BandEnergyLt300 >= 0.60, $"Reference ambience <300Hz={ambience.BandEnergyLt300:P1} < 60%");
        Assert.True(ambience.SpectralCentroidHz < 280.0, $"Reference ambience centroid={ambience.SpectralCentroidHz:F1} Hz >= 280 Hz");
    }

    [Fact]
    public async Task T1_F03_UnmannedProbeEvent_GeneratesNarrowbandTelemetryPingWav()
    {
        await using var companion = await CompanionHarness.StartServeAsync();
        await companion.Client.PostConfigAsync(new CompanionConfigUpdateDto
        {
            Language = "en",
            IdleChatterEnabled = false,
            AmbienceEnabled = false,
            MasterVolume = 1.0f,
            VoiceVolume = 1.0f
        });

        var probeSnap = ContractValidator.CreateSampleTelemetry(
            vesselName: "Pioneer Probe 1",
            bodyName: "Duna",
            situation: "ORBITING",
            altitudeM: 120000,
            isManned: false,
            crewNames: []);

        await companion.Client.PostTelemetryAsync(probeSnap);
        await companion.Client.PostEventAsync(new FlightEventRequestDto
        {
            EventType = "ScienceTransmission",
            TelemetrySnapshot = probeSnap,
            Details = "Transmitting science telemetry ping"
        });

        var items = await companion.Client.WaitForNewSubtitlesAsync(0, 1, TimeSpan.FromSeconds(45));
        Assert.Contains(items, i => i.IsProbePing || !ContractValidator.IsKerbalRole(i.SpeakerRole));

        var wavs = await companion.WaitForWavFilesAsync(1, TimeSpan.FromSeconds(15));
        var reports = new List<SpectralReport>();
        foreach (var w in wavs)
            reports.Add(await SpectralAnalyzer.AnalyzeFileAsync(w));

        var ping = reports.FirstOrDefault(r => r.BandEnergy1kTo3k >= 0.70 && r.VoicedFrameRatio < 0.15);
        string diag = string.Join("; ", reports.Select(r => $"Dur={r.DurationSec:F2}s,1k-3k={r.BandEnergy1kTo3k:F3},Voiced={r.VoicedFrameRatio:F3},F0={r.EstimatedF0Hz:F1},Top3={r.Top3TonalConcentrationRatio:F3}"));
        Assert.True(ping != null, $"No probe ping report matched (1k-3k>=0.70, Voiced<0.15): [{diag}]");
        Assert.InRange(ping!.PeakFrequencyHz, 1000.0, 2900.0);
        Assert.True(ping.BandEnergyLt300 < 0.05, $"Probe ping <300Hz={ping.BandEnergyLt300:P1}");
        Assert.True(ping.Top3TonalConcentrationRatio >= 0.25, $"Probe ping top-3 tonal conc={ping.Top3TonalConcentrationRatio:F2}");
    }

    [Fact]
    public async Task T1_F03_ProbePingWav_ContainsNoSpeechFormantsOrQuindar()
    {
        await using var companion = await CompanionHarness.StartServeAsync();
        await companion.Client.PostConfigAsync(new CompanionConfigUpdateDto
        {
            Language = "de",
            IdleChatterEnabled = false,
            AmbienceEnabled = false,
            MasterVolume = 1.0f,
            VoiceVolume = 1.0f
        });

        var probeSnap = ContractValidator.CreateSampleTelemetry(
            vesselName: "Surveyor-3",
            bodyName: "Mun",
            isManned: false,
            crewNames: []);
        await companion.Client.PostTelemetryAsync(probeSnap);
        await companion.Client.PostEventAsync(new FlightEventRequestDto
        {
            EventType = "IdleChatter",
            TelemetrySnapshot = probeSnap,
            Details = "Periodic probe beacon"
        });

        await companion.Client.WaitForNewSubtitlesAsync(0, 1, TimeSpan.FromSeconds(45));
        var wavs = await companion.WaitForWavFilesAsync(1, TimeSpan.FromSeconds(15));

        var reports = new List<SpectralReport>();
        foreach (var w in wavs)
            reports.Add(await SpectralAnalyzer.AnalyzeFileAsync(w));

        var ping = reports.FirstOrDefault(r => r.VoicedFrameRatio < 0.15);
        Assert.NotNull(ping);
        Assert.True(ping!.VoicedFrameRatio < 0.15);
        Assert.False(ping.IntroQuindar.Detected && ping.OutroQuindar.Detected, "Probe ping should not carry dual speech Quindar framing.");
    }

    [Fact]
    public async Task T1_F03_AmbienceOutput_DominatedBySub300HzRumble()
    {
        await using var companion = await CompanionHarness.StartServeAsync();
        await companion.Client.PostConfigAsync(new CompanionConfigUpdateDto
        {
            Language = "de",
            IdleChatterEnabled = false,
            ChatterFrequencySeconds = 120,
            AmbienceEnabled = true,
            MasterVolume = 1.0f,
            VoiceVolume = 0.0f
        });

        var snap = ContractValidator.CreateSampleTelemetry(
            isManned: true,
            crewNames: ["Jebediah Kerman"],
            masterVolume: 1.0f,
            voiceVolume: 0.0f);
        await companion.Client.PostTelemetryAsync(snap);

        var poll = await companion.Client.PollChatterAsync(0);
        Assert.True(poll.AmbienceActive, "Expected AmbienceActive=true when AmbienceEnabled=true and InFlight=true.");

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        HealthStatusDto? health = null;
        while (DateTime.UtcNow < deadline)
        {
            health = await companion.Client.GetHealthAsync();
            if (health.AmbiencePlaying && health.AmbienceFramesGenerated > 0)
                break;
            await Task.Delay(150);
        }

        Assert.NotNull(health);
        Assert.True(health!.AmbiencePlaying, "Expected live runtime AmbiencePlaying=true.");
        Assert.True(health.AmbienceFramesGenerated > 0, $"Expected AmbienceFramesGenerated > 0, got {health.AmbienceFramesGenerated}.");

        var ambienceWav = await companion.WaitForAmbienceWavAsync(TimeSpan.FromSeconds(5));
        var amb = await SpectralAnalyzer.AnalyzeFileAsync(ambienceWav);
        Assert.True(amb.BandEnergyLt300 >= 0.55, $"Ambience <300Hz ratio={amb.BandEnergyLt300:P1}");
        Assert.True(amb.SpectralCentroidHz < 300.0, $"Ambience centroid={amb.SpectralCentroidHz:F1} Hz");
    }
}
