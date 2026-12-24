using System;
using System.Collections.Generic;
using KspMissionControl.Companion.Audio;
using KspMissionControl.Contracts;
using Xunit;

namespace KspMissionControl.UnitTests;

public sealed class KerbaleseDspTests
{
    private const int Sr = KerbaleseDsp.SampleRate;

    [Fact]
    public void TrimSilence_RemovesLeadingTrailingSilence_AndHandlesNearSilent()
    {
        int halfSec = Sr / 2;
        float[] tone = AudioTestHelpers.GenerateSine(1000.0, 0.5, amplitude: 0.3f);
        float[] padded = new float[halfSec + tone.Length + halfSec];
        Array.Copy(tone, 0, padded, halfSec, tone.Length);

        float[] trimmed = KerbaleseDsp.TrimSilence(padded);
        Assert.InRange(trimmed.Length, 20500, 25000);
        Assert.All(trimmed, s => Assert.True(float.IsFinite(s)));

        Assert.Empty(KerbaleseDsp.TrimSilence(new float[22050]));
        float[] nearSilent = new float[22050];
        Array.Fill(nearSilent, 1e-5f);
        Assert.Empty(KerbaleseDsp.TrimSilence(nearSilent));
    }

    [Fact]
    public void ReverseKerbalese_WholeUtterance_ReversesChirpAndOrder()
    {
        float[] chirp = AudioTestHelpers.GenerateLinearChirp(400.0, 1800.0, 1.0, amplitude: 0.4f);
        float[] reversedChirp = KerbaleseDsp.ReverseKerbalese(chirp, ReversalMode.WholeUtterance);

        int half = reversedChirp.Length / 2;
        double firstHalfFreq = AudioTestHelpers.EstimatePeakFrequencyHz(reversedChirp.AsSpan(0, half));
        double secondHalfFreq = AudioTestHelpers.EstimatePeakFrequencyHz(reversedChirp.AsSpan(half));
        Assert.True(firstHalfFreq > secondHalfFreq + 400.0, $"Expected descending chirp, got {firstHalfFreq:F1} -> {secondHalfFreq:F1} Hz");

        // Asymmetric two-burst signal: 800 Hz (0.3s) + 0.1s gap + 2000 Hz (0.3s)
        float[] b1 = AudioTestHelpers.GenerateSine(800.0, 0.3, 0.4f);
        float[] b2 = AudioTestHelpers.GenerateSine(2000.0, 0.3, 0.4f);
        int gap = (int)(0.1 * Sr);
        float[] bursts = new float[b1.Length + gap + b2.Length];
        Array.Copy(b1, 0, bursts, 0, b1.Length);
        Array.Copy(b2, 0, bursts, b1.Length + gap, b2.Length);

        float[] revBursts = KerbaleseDsp.ReverseKerbalese(bursts, ReversalMode.WholeUtterance);
        double f1 = AudioTestHelpers.EstimatePeakFrequencyHz(revBursts.AsSpan(0, b2.Length));
        double f2 = AudioTestHelpers.EstimatePeakFrequencyHz(revBursts.AsSpan(revBursts.Length - b1.Length));
        Assert.InRange(f1, 1950.0, 2050.0);
        Assert.InRange(f2, 750.0, 850.0);
    }

    [Fact]
    public void ReverseKerbalese_WordChunks_ReversesEachChunkWithoutClicks()
    {
        float[] rising = AudioTestHelpers.GenerateLinearChirp(500.0, 1500.0, 0.4, 0.4f);
        float[] falling = AudioTestHelpers.GenerateLinearChirp(1800.0, 600.0, 0.4, 0.4f);
        int gap = (int)(0.12 * Sr); // 120 ms silent dip

        float[] combined = new float[rising.Length + gap + falling.Length];
        Array.Copy(rising, 0, combined, 0, rising.Length);
        Array.Copy(falling, 0, combined, rising.Length + gap, falling.Length);

        float[] result = KerbaleseDsp.ReverseKerbalese(combined, ReversalMode.WordChunks);

        // Chunk 1 should now fall (early > late), Chunk 2 should now rise (early < late)
        int seg = (int)(0.15 * Sr);
        double c1Start = AudioTestHelpers.EstimatePeakFrequencyHz(result.AsSpan(0, seg));
        double c1End = AudioTestHelpers.EstimatePeakFrequencyHz(result.AsSpan(rising.Length - seg, seg));
        Assert.True(c1Start > c1End + 300.0, $"Chunk 1 should reverse to falling: {c1Start:F1} -> {c1End:F1}");

        int c2Offset = rising.Length + gap;
        double c2Start = AudioTestHelpers.EstimatePeakFrequencyHz(result.AsSpan(c2Offset, seg));
        double c2End = AudioTestHelpers.EstimatePeakFrequencyHz(result.AsSpan(result.Length - seg, seg));
        Assert.True(c2End > c2Start + 300.0, $"Chunk 2 should reverse to rising: {c2Start:F1} -> {c2End:F1}");

        float maxDelta = 0f;
        for (int i = 1; i < result.Length; i++)
        {
            float d = Math.Abs(result[i] - result[i - 1]);
            if (d > maxDelta)
            {
                maxDelta = d;
            }
        }
        Assert.True(maxDelta < 0.25f, $"Click detected: maxDelta={maxDelta}");
    }

    [Theory]
    [InlineData(0.8)]
    [InlineData(3.5)]
    [InlineData(4.2)]
    [InlineData(4.8)]
    public void PitchShiftWsola_KerbalAndCapComSemitones_AccurateWithin1Percent(double semitones)
    {
        float[] sine = AudioTestHelpers.GenerateSine(440.0, 1.0, 0.4f);
        float[] shifted = KerbaleseDsp.PitchShiftWsola(sine, semitones);

        Assert.Equal(sine.Length, shifted.Length);
        Assert.All(shifted, s => Assert.True(float.IsFinite(s)));

        double expectedHz = 440.0 * Math.Pow(2.0, semitones / 12.0);
        double measuredHz = AudioTestHelpers.EstimatePeakFrequencyHz(shifted);
        double relErr = Math.Abs(measuredHz - expectedHz) / expectedHz;
        Assert.True(relErr < 0.01, $"Pitch shift +{semitones}: expected {expectedHz:F2} Hz, got {measuredHz:F2} Hz (err {relErr:P3})");

        // Also check harmonic complex (180 Hz) preserves length and remains finite
        float[] complex = AudioTestHelpers.GenerateHarmonicSpeech(180.0, 1.0, maxHarmonic: 6);
        float[] shiftedComplex = KerbaleseDsp.PitchShiftWsola(complex, semitones);
        Assert.Equal(complex.Length, shiftedComplex.Length);
        Assert.All(shiftedComplex, s => Assert.True(float.IsFinite(s)));
    }

    [Fact]
    public void BandpassAndSaturation_WhiteNoiseAndSpeech_MatchesChattererEnvelope()
    {
        float[] noise = AudioTestHelpers.GenerateWhiteNoise(2.0, seed: 42);
        float[] filteredNoise = KerbaleseDsp.ApplyBandpassAndSaturation(noise, 350.0, 2550.0, 1.8);
        double[] noisePsd = AudioTestHelpers.ComputeWelchPsd(filteredNoise);
        var noiseBands = AudioTestHelpers.ComputeBandEnergyFractions(noisePsd);

        Assert.True(noiseBands.Lt300 < 0.02, $"Noise <300 Hz too high: {noiseBands.Lt300:P2}");
        Assert.InRange(noiseBands.Pass300To3000, 0.86, 0.998);
        Assert.True(noiseBands.RelGt3kDb <= -17.0, $"Noise >3kHz roll-off insufficient: {noiseBands.RelGt3kDb:F2} dB");
        Assert.True(noiseBands.Gt5000 < 0.01, $"Noise >5kHz too high: {noiseBands.Gt5000:P3}");

        float[] speech = AudioTestHelpers.GenerateHarmonicSpeech(180.0, 2.0, maxHarmonic: 40);
        float[] filteredSpeech = KerbaleseDsp.ApplyBandpassAndSaturation(speech, 350.0, 2550.0, 1.8);
        double[] speechPsd = AudioTestHelpers.ComputeWelchPsd(filteredSpeech);
        var speechBands = AudioTestHelpers.ComputeBandEnergyFractions(speechPsd);

        Assert.True(speechBands.Lt300 < 0.02, $"Speech <300 Hz too high: {speechBands.Lt300:P2}");
        Assert.InRange(speechBands.Pass300To3000, 0.86, 0.998);
        Assert.True(speechBands.RelGt3kDb <= -17.0, $"Speech >3kHz roll-off insufficient: {speechBands.RelGt3kDb:F2} dB");
        Assert.True(speechBands.Gt5000 < 0.01, $"Speech >5kHz too high: {speechBands.Gt5000:P3}");
    }

    [Fact]
    public void NormalizeRmsAndLimit_TargetsMinus19Dbfs_NeverClipsInt16()
    {
        float[] spiky = new float[Sr];
        for (int i = 0; i < spiky.Length; i++)
        {
            double baseWave = 0.08 * Math.Sin(2.0 * Math.PI * 600.0 * i / Sr);
            double spike = (i % 4410 < 40) ? 1.5 * Math.Sin(2.0 * Math.PI * 900.0 * i / Sr) : 0.0;
            spiky[i] = (float)(baseWave + spike);
        }

        float[] norm = KerbaleseDsp.NormalizeRmsAndLimit(spiky, targetRmsDbfs: -19.0, maxPeak: 0.95f);
        double activeDbfs = AudioTestHelpers.ComputeActiveRmsDbfs(norm);
        float peak = AudioTestHelpers.ComputePeakAbs(norm);

        Assert.InRange(activeDbfs, -19.5, -18.5);
        Assert.True(peak <= 0.95f, $"Peak exceeded ceiling: {peak}");
    }

    [Fact]
    public void FullPipeline_QuindarFraming_Has2524IntroAnd2475Outro()
    {
        float[] speech = AudioTestHelpers.GenerateHarmonicSpeech(180.0, 1.5);
        var opts = new KerbaleseDspOptions(PitchShiftSemitones: 3.8, CommNetState: CommNetState.Green, EnableQuindar: true, Seed: 1337);

        float[] processed = KerbaleseDsp.ProcessVoice(speech, Sr, opts);
        Assert.True(processed.Length > speech.Length);

        int toneLen = (int)(0.25 * Sr); // 11025 samples
        int gapLen = (int)(0.04 * Sr);  // 1764 samples

        var intro = processed.AsSpan(0, toneLen);
        var outro = processed.AsSpan(processed.Length - toneLen, toneLen);
        var middle = processed.AsSpan(toneLen + gapLen, processed.Length - 2 * (toneLen + gapLen));

        double introFreq = AudioTestHelpers.EstimatePeakFrequencyHz(intro);
        double introRms = AudioTestHelpers.ComputeRmsDbfs(intro);
        double outroFreq = AudioTestHelpers.EstimatePeakFrequencyHz(outro);
        double outroRms = AudioTestHelpers.ComputeRmsDbfs(outro);
        double voiceActiveRms = AudioTestHelpers.ComputeActiveRmsDbfs(middle);

        Assert.InRange(introFreq, 2514.0, 2534.0);
        Assert.InRange(introRms, -24.0, -22.0);
        Assert.InRange(outroFreq, 2465.0, 2485.0);
        Assert.InRange(outroRms, -24.0, -22.0);
        Assert.InRange(voiceActiveRms, -20.5, -17.5);
    }

    [Fact]
    public void CommNetStates_GreenVsOrangeVsBlackoutVsNoSignal()
    {
        float[] speechWithGap = new float[2 * Sr];
        float[] active = AudioTestHelpers.GenerateHarmonicSpeech(180.0, 0.8);
        Array.Copy(active, 0, speechWithGap, 0, active.Length);
        // Middle 0.4 s is silent gap [0.8s .. 1.2s]
        Array.Copy(active, 0, speechWithGap, (int)(1.2 * Sr), active.Length);

        float[] green = KerbaleseDsp.ApplyCommNetDegradation(speechWithGap, CommNetState.Green, seed: 101);
        float[] orange = KerbaleseDsp.ApplyCommNetDegradation(speechWithGap, CommNetState.Orange, seed: 101);
        float[] blackout = KerbaleseDsp.ApplyCommNetDegradation(speechWithGap, CommNetState.PlasmaBlackout, seed: 101);
        float[] noSignal = KerbaleseDsp.ApplyCommNetDegradation(speechWithGap, CommNetState.NoSignal, seed: 101);

        // Quiet gap RMS check
        int gapStart = (int)(0.85 * Sr);
        int gapSamples = (int)(0.30 * Sr);
        double greenNoiseDbfs = AudioTestHelpers.ComputeRmsDbfs(green.AsSpan(gapStart, gapSamples));
        double orangeNoiseDbfs = AudioTestHelpers.ComputeRmsDbfs(orange.AsSpan(gapStart, gapSamples));

        Assert.InRange(greenNoiseDbfs, -38.0, -34.0);
        Assert.True(orangeNoiseDbfs >= greenNoiseDbfs + 10.0, $"Orange noise {orangeNoiseDbfs:F2} dB should be >=10 dB over Green {greenNoiseDbfs:F2} dB");

        // Verify Orange micro-dropout attenuation creates measurable envelope difference vs Green on continuous active tone
        float[] steadyTone = AudioTestHelpers.GenerateSine(1000.0, 2.0, amplitude: 0.25f);
        float[] orangeTone = KerbaleseDsp.ApplyCommNetDegradation(steadyTone, CommNetState.Orange, seed: 202);
        var frameRms = new List<double>();
        for (int i = 0; i + 882 <= orangeTone.Length; i += 882) // 20 ms frames
        {
            frameRms.Add(AudioTestHelpers.ComputeRmsDbfs(orangeTone.AsSpan(i, 882)));
        }
        frameRms.Sort();
        Assert.True(frameRms[^1] - frameRms[0] > 3.0, "Orange dropouts should create detectable frame RMS dips.");

        // PlasmaBlackout: ~1.0 s static around -18 dBFS, passband >90%
        Assert.Equal(Sr, blackout.Length);
        double blackoutRms = AudioTestHelpers.ComputeRmsDbfs(blackout);
        Assert.InRange(blackoutRms, -20.0, -16.0);
        double[] blackoutPsd = AudioTestHelpers.ComputeWelchPsd(blackout);
        var blackoutBands = AudioTestHelpers.ComputeBandEnergyFractions(blackoutPsd);
        Assert.True(blackoutBands.Pass300To3000 > 0.90);

        // NoSignal: empty
        Assert.Empty(noSignal);
    }

    [Fact]
    public void ResampleTo44100_AndSpeakerPresets_ProduceExpectedParameters()
    {
        // Upsample 22050 Hz Piper-style sine at 1000 Hz -> 44100 Hz
        float[] piperSine = AudioTestHelpers.GenerateSine(1000.0, 0.5, amplitude: 0.4f, sampleRate: 22050);
        var jebOpts = KerbaleseDspOptions.ForSpeaker(SpeakerRole.KerbalPilot, "Jebediah Kerman");
        var valOpts = KerbaleseDspOptions.ForSpeaker(SpeakerRole.KerbalPilot, "Valentina Kerman");
        var capcomOpts = KerbaleseDspOptions.ForSpeaker(SpeakerRole.MissionControl, "CapCom");

        Assert.Equal(3.5, jebOpts.PitchShiftSemitones);
        Assert.Equal(4.8, valOpts.PitchShiftSemitones);
        Assert.Equal(2650.0, valOpts.LowPassHz);
        Assert.InRange(capcomOpts.PitchShiftSemitones, 0.0, 1.2);

        float[] processed = KerbaleseDsp.ProcessVoice(piperSine, 22050, capcomOpts);
        Assert.True(processed.Length > Sr / 2);
        Assert.True(AudioTestHelpers.ComputePeakAbs(processed) <= 0.95f);
    }

    [Theory]
    [InlineData(-4.0)]
    [InlineData(0.8)]
    [InlineData(3.5)]
    [InlineData(4.2)]
    [InlineData(4.8)]
    public void PitchShiftWsola_UnfadedShortAndLongSines_StayPeakBoundedAndPitchAccurate(double semitones)
    {
        // 64-sample un-faded 0.5-amp sine
        float[] shortSine = new float[64];
        for (int i = 0; i < shortSine.Length; i++)
        {
            shortSine[i] = 0.5f * MathF.Sin(2f * MathF.PI * 500f * i / Sr);
        }

        float[] shiftedShort = KerbaleseDsp.PitchShiftWsola(shortSine, semitones);
        Assert.Equal(shortSine.Length, shiftedShort.Length);
        Assert.All(shiftedShort, s => Assert.True(float.IsFinite(s)));
        float shortPeak = AudioTestHelpers.ComputePeakAbs(shiftedShort);
        Assert.True(shortPeak <= 0.5f * 1.15f && shortPeak <= 0.6f,
            $"64-sample WSOLA peak blowup at {semitones} st: peak={shortPeak}");

        // 44100-sample (1.0 s) un-faded 0.5-amp 500 Hz sine
        float[] longSine = AudioTestHelpers.GenerateSine(500.0, 1.0, amplitude: 0.5f);
        float[] shiftedLong = KerbaleseDsp.PitchShiftWsola(longSine, semitones);
        Assert.Equal(longSine.Length, shiftedLong.Length);
        Assert.All(shiftedLong, s => Assert.True(float.IsFinite(s)));
        float longPeak = AudioTestHelpers.ComputePeakAbs(shiftedLong);
        Assert.True(longPeak <= 0.5f * 1.15f && longPeak <= 0.6f,
            $"44100-sample WSOLA peak blowup at {semitones} st: peak={longPeak}");

        double expectedHz = 500.0 * Math.Pow(2.0, semitones / 12.0);
        double measuredHz = AudioTestHelpers.EstimatePeakFrequencyHz(shiftedLong);
        double relErr = Math.Abs(measuredHz - expectedHz) / expectedHz;
        Assert.True(relErr < 0.01,
            $"Pitch accuracy failed at {semitones} st: expected {expectedHz:F2} Hz, got {measuredHz:F2} Hz (err={relErr:P3})");
    }

    [Fact]
    public void TrimSilence_RetainsUltraQuiet1e6Signal_AndDropsNumericalNoiseBelow1e7()
    {
        // Ultra-quiet genuine 1e-6f TTS-like signal with leading/trailing silence
        int pad = Sr / 5; // 0.2 s
        float[] quietSine = AudioTestHelpers.GenerateSine(500.0, 0.5, amplitude: 1e-6f);
        float[] paddedQuiet = new float[pad + quietSine.Length + pad];
        Array.Copy(quietSine, 0, paddedQuiet, pad, quietSine.Length);

        float[] trimmed = KerbaleseDsp.TrimSilence(paddedQuiet);
        Assert.NotEmpty(trimmed);
        Assert.InRange(trimmed.Length, quietSine.Length - 1000, quietSine.Length + 3000);

        var opts = new KerbaleseDspOptions(PitchShiftSemitones: 3.5, CommNetState: CommNetState.Green, EnableQuindar: false, Seed: 7);
        float[] processed = KerbaleseDsp.ProcessVoice(paddedQuiet, Sr, opts);
        Assert.NotEmpty(processed);
        Assert.InRange(AudioTestHelpers.ComputeActiveRmsDbfs(processed), -21.0, -17.0);

        // Numerical noise (< 1e-7f) must still return empty
        float[] subFloorNoise = AudioTestHelpers.GenerateWhiteNoise(0.5, seed: 99, amplitude: 5e-8f);
        Assert.Empty(KerbaleseDsp.TrimSilence(subFloorNoise));
    }

    [Fact]
    public void ReverseKerbalese_LeadingBlipBeforeLongSilence_DoesNotLeaveUnclampedGap()
    {
        // 20 ms leading blip + 500 ms silence + 300 ms W1 (450 Hz) + 300 ms silence + 300 ms W2 (900 Hz)
        float[] blip = AudioTestHelpers.GenerateSine(700.0, 0.02, amplitude: 0.4f);
        int longSilence = (int)(0.50 * Sr);
        float[] w1 = AudioTestHelpers.GenerateSine(450.0, 0.30, amplitude: 0.4f);
        int midSilence = (int)(0.30 * Sr);
        float[] w2 = AudioTestHelpers.GenerateSine(900.0, 0.30, amplitude: 0.4f);

        float[] input = new float[blip.Length + longSilence + w1.Length + midSilence + w2.Length];
        int pos = 0;
        Array.Copy(blip, 0, input, pos, blip.Length);
        pos += blip.Length + longSilence;
        Array.Copy(w1, 0, input, pos, w1.Length);
        pos += w1.Length + midSilence;
        Array.Copy(w2, 0, input, pos, w2.Length);

        float[] reversed = KerbaleseDsp.ReverseKerbalese(input, ReversalMode.WordChunks);

        // Expect W1 (300 ms) + clamped gap (<=180 ms) + W2 (300 ms) = ~780 ms (~34398 samples).
        // Without discarding leading blip's currentChunkStartBlock, the 500 ms silence would remain (~56448 samples).
        Assert.InRange(reversed.Length, (int)(0.62 * Sr), (int)(0.82 * Sr));

        // Verify W1 comes first (~450 Hz) and W2 comes last (~900 Hz)
        double f1 = AudioTestHelpers.EstimatePeakFrequencyHz(reversed.AsSpan(0, w1.Length));
        double f2 = AudioTestHelpers.EstimatePeakFrequencyHz(reversed.AsSpan(reversed.Length - w2.Length, w2.Length));
        Assert.InRange(f1, 420.0, 480.0);
        Assert.InRange(f2, 870.0, 930.0);
    }

    [Fact]
    public void TrimSilence_DcBiasedSpeechInZeroPadding_TrimsCleanlyWhileConstantDcReturnsEmpty()
    {
        int halfSec = Sr / 2;
        float[] speech = AudioTestHelpers.GenerateSine(600.0, 0.5, amplitude: 0.05f);
        for (int i = 0; i < speech.Length; i++)
        {
            speech[i] += 0.3f;
        }

        float[] padded = new float[halfSec + speech.Length + halfSec];
        Array.Copy(speech, 0, padded, halfSec, speech.Length);

        float[] trimmed = KerbaleseDsp.TrimSilence(padded);
        Assert.InRange(trimmed.Length, 22050, 25000);
        Assert.All(trimmed, s => Assert.True(float.IsFinite(s)));

        float[] constantDc = new float[halfSec];
        Array.Fill(constantDc, 1e-5f);
        Assert.Empty(KerbaleseDsp.TrimSilence(constantDc));
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    [InlineData(1000.0)]
    [InlineData(-1000.0)]
    public void PitchShiftWsola_NonFiniteOrExtremeSemitones_RemainsFiniteAndBounded(double semitones)
    {
        float[] sine = AudioTestHelpers.GenerateSine(500.0, 0.1, amplitude: 0.4f);
        float[] result = KerbaleseDsp.PitchShiftWsola(sine, semitones);

        Assert.Equal(sine.Length, result.Length);
        Assert.All(result, s => Assert.True(float.IsFinite(s)));
    }
}
