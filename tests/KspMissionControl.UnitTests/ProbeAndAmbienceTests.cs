using System;
using System.Threading.Tasks;
using KspMissionControl.Companion.Audio;
using KspMissionControl.Contracts;
using Xunit;

namespace KspMissionControl.UnitTests;

public sealed class ProbeAndAmbienceTests
{
    private const int Sr = KerbaleseDsp.SampleRate;

    [Theory]
    [InlineData(101)]
    [InlineData(202)]
    [InlineData(303)]
    public void ProbePingSynthesizer_TelemetryPing_In1100To2800HzBand(int seed)
    {
        float[] ping = ProbePingSynthesizer.Synthesize(ProbeSignalKind.TelemetryPing, CommNetState.Green, seed);
        double durationSec = (double)ping.Length / Sr;

        Assert.InRange(durationSec, 0.20, 1.00);
        double peakHz = AudioTestHelpers.EstimatePeakFrequencyHz(ping);
        Assert.InRange(peakHz, 1100.0, 2800.0);

        double[] psd = AudioTestHelpers.ComputeWelchPsd(ping);
        var bands = AudioTestHelpers.ComputeBandEnergyFractions(psd);
        Assert.True(bands.Pass300To3000 > 0.90, $"Passband energy too low: {bands.Pass300To3000:P2}");
        Assert.True(bands.Gt5000 < 0.01, $"High-freq leakage >5kHz: {bands.Gt5000:P3}");

        double activeDbfs = AudioTestHelpers.ComputeActiveRmsDbfs(ping);
        Assert.InRange(activeDbfs, -21.0, -17.0);
    }

    [Fact]
    public void ProbePingSynthesizer_SstvPreamble_CenteredNear1700Hz()
    {
        float[] sstv = ProbePingSynthesizer.Synthesize(ProbeSignalKind.SstvPreamble, CommNetState.Green, seed: 55);
        double durationSec = (double)sstv.Length / Sr;

        Assert.InRange(durationSec, 0.60, 1.20);

        double[] psd = AudioTestHelpers.ComputeWelchPsd(sstv);
        double centroid = AudioTestHelpers.ComputeSpectralCentroidHz(psd);
        var bands = AudioTestHelpers.ComputeBandEnergyFractions(psd);

        Assert.InRange(centroid, 1200.0, 2300.0);
        Assert.True(bands.Pass300To3000 > 0.95, $"Passband energy too low: {bands.Pass300To3000:P2}");
        Assert.True(bands.Gt5000 < 0.01, $"High-freq leakage >5kHz: {bands.Gt5000:P3}");

        Assert.Empty(ProbePingSynthesizer.Synthesize(ProbeSignalKind.TelemetryPing, CommNetState.NoSignal, seed: 55));
        float[] blackout = ProbePingSynthesizer.Synthesize(ProbeSignalKind.TelemetryPing, CommNetState.PlasmaBlackout, seed: 55);
        Assert.Equal(Sr, blackout.Length);
    }

    [Fact]
    public void AmbienceSynthesizer_DominatedBySub300Hz_SeamlessLoop()
    {
        float[] ambience = AmbienceSynthesizer.SynthesizeCabinAmbience(8.0, seed: 777);
        Assert.Equal(8 * Sr, ambience.Length);

        double[] psd = AudioTestHelpers.ComputeWelchPsd(ambience);
        var bands = AudioTestHelpers.ComputeBandEnergyFractions(psd);

        Assert.True(bands.Lt300 > 0.85, $"Expected >85% energy <300 Hz, got {bands.Lt300:P2}");
        Assert.True(bands.Gt1000 < 0.01, $"Expected <1% energy >1000 Hz, got {bands.Gt1000:P3}");

        double rmsDbfs = AudioTestHelpers.ComputeRmsDbfs(ambience);
        Assert.InRange(rmsDbfs, -26.0, -22.0);

        float boundaryJump = Math.Abs(ambience[0] - ambience[^1]);
        Assert.True(boundaryJump < 0.05f, $"Loop seam discontinuity too large: {boundaryJump}");
    }

    [Fact]
    public void Determinism_SameSeedProducesBitwiseIdenticalAudio()
    {
        float[] speech = AudioTestHelpers.GenerateHarmonicSpeech(180.0, 1.0);
        var opts = KerbaleseDspOptions.ForSpeaker(SpeakerRole.KerbalScientist, "Bob Kerman", CommNetState.Orange, seed: 4242);

        float[] v1 = KerbaleseDsp.ProcessVoice(speech, Sr, opts);
        float[] v2 = KerbaleseDsp.ProcessVoice(speech, Sr, opts);
        Assert.Equal(v1, v2);

        float[] p1 = ProbePingSynthesizer.Synthesize(ProbeSignalKind.TelemetryPing, CommNetState.Green, seed: 77);
        float[] p2 = ProbePingSynthesizer.Synthesize(ProbeSignalKind.TelemetryPing, CommNetState.Green, seed: 77);
        Assert.Equal(p1, p2);

        float[] a1 = AmbienceSynthesizer.SynthesizeCabinAmbience(4.0, seed: 888);
        float[] a2 = AmbienceSynthesizer.SynthesizeCabinAmbience(4.0, seed: 888);
        Assert.Equal(a1, a2);
    }

    [Fact]
    public async Task EndToEnd_DspToWavToHeadlessPlayback_RoundTripsCleanly()
    {
        // Simulate 22050 Hz Piper TTS input -> KerbaleseDsp -> WavWriter -> AudioPlaybackService (Headless)
        float[] piperSpeech = AudioTestHelpers.GenerateHarmonicSpeech(170.0, 0.8, sampleRate: 22050);
        var opts = KerbaleseDspOptions.ForSpeaker(SpeakerRole.KerbalPilot, "Jebediah Kerman", CommNetState.Green, seed: 9001);

        float[] kerbalese = KerbaleseDsp.ProcessVoice(piperSpeech, inputSampleRate: 22050, opts);
        Assert.NotEmpty(kerbalese);
        Assert.True(AudioTestHelpers.ComputePeakAbs(kerbalese) <= 0.95f);

        byte[] wavBytes = WavWriter.ToBytes(kerbalese, KerbaleseDsp.SampleRate, channels: 1);
        WavData decoded = WavWriter.ReadFromBytes(wavBytes);
        Assert.Equal(KerbaleseDsp.SampleRate, decoded.SampleRate);
        Assert.Equal(kerbalese.Length, decoded.Samples.Length);

        await using var playback = new AudioPlaybackService(new AudioPlaybackOptions
        {
            NoAudioDevice = true,
            PreferredBackend = AudioBackend.Headless
        });
        playback.SetVolumes(0.8f, 0.75f); // EffectiveGain = 0.6f

        PlayedAudioRecord? record = await playback.EnqueueAsync(decoded.Samples, decoded.SampleRate, decoded.Channels, tag: "jeb-e2e");
        Assert.NotNull(record);
        Assert.Equal("jeb-e2e", record!.Tag);
        Assert.Equal("Headless", record.BackendUsed);
        Assert.Equal(decoded.Samples.Length, record.SampleCount);
        Assert.InRange(record.EffectiveGain, 0.599f, 0.601f);
        Assert.True(record.MeasuredRms > 0.01f);
        Assert.True(record.MeasuredPeak < 0.60f);
    }
}
