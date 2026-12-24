using KspMissionControl.E2ETests.Infrastructure;
using Xunit;

namespace KspMissionControl.E2ETests.Tier1_FeatureCoverage;

[Trait("Tier", "Tier1")]
[Trait("Feature", "F04")]
public sealed class F04_CommNetDegradationTests
{
    [Fact]
    [Trait("Category", "SelfCheck")]
    public async Task T1_F04_ReferenceVoidnoise_MatchesStaticProfile()
    {
        var refDir = TestEnvironment.RequireReferenceAudioDir();
        var report = await SpectralAnalyzer.AnalyzeFileAsync(Path.Combine(refDir, "chatter", "voidnoise.ogg"));

        Assert.True(report.BandEnergy300To3000 >= 0.85, $"voidnoise 300-3000Hz={report.BandEnergy300To3000:P1}");
        Assert.InRange(report.OverallRmsDbfs, -24.0, -12.0);
        Assert.True(report.SpectralFlatness >= 0.35, $"voidnoise flatness={report.SpectralFlatness:F3} < 0.35");
        Assert.True(report.VoicedFrameRatio < 0.10, $"voidnoise voiced ratio={report.VoicedFrameRatio:F2}");
    }

    [Fact]
    public async Task T1_F04_GreenCommNet_MaintainsLowHissFloorAndZeroDropouts()
    {
        await using var companion = await CompanionHarness.StartServeAsync();
        var greenSnap = ContractValidator.CreateSampleTelemetry(
            commNetState: "Green",
            signalStrength: 0.98,
            inPlasma: false);

        await companion.Client.PostTelemetryAsync(greenSnap);
        await companion.Client.PostEventAsync(new FlightEventRequestDto
        {
            EventType = "Launch",
            TelemetrySnapshot = greenSnap,
            Details = "Green CommNet launch"
        });

        await companion.Client.WaitForNewSubtitlesAsync(0, 1, TimeSpan.FromSeconds(45));
        var wavs = await companion.WaitForWavFilesAsync(1, TimeSpan.FromSeconds(15));
        var report = await SpectralAnalyzer.AnalyzeFileAsync(wavs[0]);

        Assert.InRange(report.NoiseFloorDbfs, -60.0, -28.0);
        Assert.Equal(0, report.MicroDropoutCount);
        Assert.True(report.BandEnergy300To3000 >= 0.80);
    }

    [Fact]
    public async Task T1_F04_OrangeCommNet_ElevatesNoiseFloorAndAddsMicroDropouts()
    {
        await using var companion = await CompanionHarness.StartServeAsync();
        var greenSnap = ContractValidator.CreateSampleTelemetry(commNetState: "Green", signalStrength: 1.0);
        await companion.Client.PostTelemetryAsync(greenSnap);
        await companion.Client.PostEventAsync(new FlightEventRequestDto
        {
            EventType = "OrbitAchieved",
            TelemetrySnapshot = greenSnap,
            Details = "Green baseline"
        });
        var first = await companion.Client.WaitForNewSubtitlesAsync(0, 1, TimeSpan.FromSeconds(45));
        var greenWavs = await companion.WaitForWavFilesAsync(1, TimeSpan.FromSeconds(15));
        var greenRep = await SpectralAnalyzer.AnalyzeFileAsync(greenWavs[0]);

        var orangeSnap = ContractValidator.CreateSampleTelemetry(
            bodyName: "Duna",
            altitudeM: 250000,
            commNetState: "Orange",
            signalStrength: 0.22);
        await companion.Client.PostTelemetryAsync(orangeSnap);
        await companion.Client.PostEventAsync(new FlightEventRequestDto
        {
            EventType = "LowFuel",
            TelemetrySnapshot = orangeSnap,
            Details = "Orange weak CommNet fuel warning"
        });
        await companion.Client.WaitForNewSubtitlesAsync(first[^1].Id, 1, TimeSpan.FromSeconds(45));
        var allWavs = await companion.WaitForWavFilesAsync(greenWavs.Count + 1, TimeSpan.FromSeconds(15));
        var orangeRep = await SpectralAnalyzer.AnalyzeFileAsync(allWavs[^1]);

        Assert.True(
            (orangeRep.NoiseFloorDbfs >= -26.0 && orangeRep.NoiseFloorDbfs >= greenRep.NoiseFloorDbfs + 6.0) ||
            orangeRep.MicroDropoutCount >= 1,
            $"Expected Orange CommNet degradation vs Green. GreenFloor={greenRep.NoiseFloorDbfs:F1}, OrangeFloor={orangeRep.NoiseFloorDbfs:F1}, OrangeDropouts={orangeRep.MicroDropoutCount}");
        Assert.True(orangeRep.BandEnergy300To3000 >= 0.75);
    }

    [Fact]
    public async Task T1_F04_PlasmaBlackout_ProducesStaticBurstOrSilence()
    {
        await using var companion = await CompanionHarness.StartServeAsync();
        var blackoutSnap = ContractValidator.CreateSampleTelemetry(
            altitudeM: 32000,
            speedMps: 2150,
            geeForce: 5.5,
            commNetState: "PlasmaBlackout",
            signalStrength: 0.0,
            inPlasma: true);

        await companion.Client.PostTelemetryAsync(blackoutSnap);
        await companion.Client.PostEventAsync(new FlightEventRequestDto
        {
            EventType = "PlasmaBlackoutEnter",
            TelemetrySnapshot = blackoutSnap,
            Details = "Peak reentry plasma sheath"
        });

        await Task.Delay(4000);
        var poll = await companion.Client.PollChatterAsync(0);
        Assert.Equal("PlasmaBlackout", poll.CurrentCommNetState);

        var wavs = companion.ListWavFiles();
        if (wavs.Count > 0)
        {
            var rep = await SpectralAnalyzer.AnalyzeFileAsync(wavs[^1]);
            bool isSilence = rep.PeakDbfs <= -60.0;
            bool isStaticBurst = rep.BandEnergy300To3000 >= 0.70 && rep.SpectralFlatness >= 0.45 && rep.VoicedFrameRatio < 0.05;
            Assert.True(isSilence || isStaticBurst,
                $"PlasmaBlackout WAV must be silence or static burst without intelligible voice. Peak={rep.PeakDbfs:F1}, Flatness={rep.SpectralFlatness:F2}, Voiced={rep.VoicedFrameRatio:F2}");
        }
    }

    [Fact]
    public async Task T1_F04_NoSignal_SuppressesVoiceOrEmitsRadioStatic()
    {
        await using var companion = await CompanionHarness.StartServeAsync();
        var noSigSnap = ContractValidator.CreateSampleTelemetry(
            bodyName: "Mun",
            altitudeM: 15000,
            commNetState: "NoSignal",
            signalStrength: 0.0,
            inPlasma: false);

        await companion.Client.PostTelemetryAsync(noSigSnap);
        await companion.Client.PostEventAsync(new FlightEventRequestDto
        {
            EventType = "LowFuel",
            TelemetrySnapshot = noSigSnap,
            Details = "Far side of Mun — no relay line of sight"
        });

        await Task.Delay(3000);
        var poll = await companion.Client.PollChatterAsync(0);
        Assert.Equal("NoSignal", poll.CurrentCommNetState);

        var wavs = companion.ListWavFiles();
        if (wavs.Count > 0)
        {
            var rep = await SpectralAnalyzer.AnalyzeFileAsync(wavs[^1]);
            bool isSilence = rep.PeakDbfs <= -60.0;
            bool isStatic = rep.SpectralFlatness >= 0.40 && rep.VoicedFrameRatio < 0.05;
            Assert.True(isSilence || isStatic,
                $"NoSignal must suppress voice or emit pure static. Peak={rep.PeakDbfs:F1}, Flatness={rep.SpectralFlatness:F2}, Voiced={rep.VoicedFrameRatio:F2}");
        }
    }
}
