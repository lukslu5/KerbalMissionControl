using KspMissionControl.E2ETests.Infrastructure;
using Xunit;
using Xunit.Sdk;

namespace KspMissionControl.E2ETests.Tier2_BoundaryAndCornerCases;

[Trait("Tier", "Tier2")]
[Trait("Feature", "F16")]
[Trait("Category", "SelfCheck")]
public sealed class F16_SpectralSelfCheckBoundaryTests
{
    [Fact]
    public async Task T2_F16_SpectralAnalyzer_RejectsCorruptOrMissingAudioFile()
    {
        var scratch = TestEnvironment.CreateRunScratchDir("bad_audio");
        try
        {
            var missing = Path.Combine(scratch, "does_not_exist.wav");
            await Assert.ThrowsAsync<XunitException>(() => SpectralAnalyzer.DecodeMono44100Async(missing));

            var corrupt = Path.Combine(scratch, "corrupt.ogg");
            await File.WriteAllBytesAsync(corrupt, [0x01, 0x02, 0x03, 0x04]);
            await Assert.ThrowsAsync<XunitException>(() => SpectralAnalyzer.DecodeMono44100Async(corrupt));
        }
        finally
        {
            await TestEnvironment.DeleteDirectoryRecursiveAsync(scratch);
        }
    }

    [Fact]
    public async Task T2_F16_SpectralAnalyzer_DetectsSyntheticClippedSineWave()
    {
        var scratch = TestEnvironment.CreateRunScratchDir("clip_sine");
        try
        {
            const int sr = 44100;
            var samples = new float[sr];
            for (int i = 0; i < samples.Length; i++)
                samples[i] = Math.Clamp((float)(1.8 * Math.Sin(2.0 * Math.PI * 1000.0 * i / sr)), -1.0f, 1.0f);

            var wav = Path.Combine(scratch, "clipped.wav");
            SpectralAnalyzer.WriteWavPcm16(wav, samples, sr);

            var rep = await SpectralAnalyzer.AnalyzeFileAsync(wav);
            Assert.True(rep.ClippedSampleRuns > 0, "Expected ClippedSampleRuns > 0 on saturated 1.8x sine wave.");
            Assert.InRange(rep.PeakFrequencyHz, 980.0, 1020.0);
        }
        finally
        {
            await TestEnvironment.DeleteDirectoryRecursiveAsync(scratch);
        }
    }

    [Fact]
    public void T2_F16_SpectralAnalyzer_Resolves2524Vs2475HzSyntheticTones()
    {
        const int sr = 44100;
        var samples = new float[sr * 2]; // 2.0 s

        // Intro 0.25s at 2524 Hz
        for (int i = 0; i < (int)(0.25 * sr); i++)
            samples[i] = (float)(0.25 * Math.Sin(2.0 * Math.PI * 2524.0 * i / sr));

        // Middle 1.0s synthetic 600 Hz speech proxy
        for (int i = (int)(0.40 * sr); i < (int)(1.50 * sr); i++)
            samples[i] = (float)(0.20 * Math.Sin(2.0 * Math.PI * 600.0 * i / sr));

        // Outro 0.25s at 2475 Hz
        int outroStart = samples.Length - (int)(0.25 * sr);
        for (int i = outroStart; i < samples.Length; i++)
            samples[i] = (float)(0.25 * Math.Sin(2.0 * Math.PI * 2475.0 * i / sr));

        var rep = SpectralAnalyzer.Analyze(samples, sr);
        Assert.True(rep.IntroQuindar.Detected);
        Assert.InRange(rep.IntroQuindar.PeakHz, 2510.0, 2538.0);
        Assert.True(rep.OutroQuindar.Detected);
        Assert.InRange(rep.OutroQuindar.PeakHz, 2461.0, 2489.0);
        Assert.True(rep.IntroQuindar.PeakHz - rep.OutroQuindar.PeakHz >= 35.0);
    }

    [Fact]
    public void T2_F16_SpectralAnalyzer_DetectsPureSilenceAsSubMinus60Dbfs()
    {
        var silence = new float[44100];
        var rep = SpectralAnalyzer.Analyze(silence, 44100);

        Assert.True(rep.PeakDbfs <= -60.0);
        Assert.True(rep.OverallRmsDbfs <= -60.0);
        Assert.Equal(0, rep.ClippedSampleRuns);
    }

    [Fact]
    public void T2_F16_SpectralAnalyzer_DetectsWhiteNoiseFlatnessAbove045()
    {
        const int sr = 44100;
        var rng = new Random(1337);
        var noise = new float[sr * 2];
        for (int i = 0; i < noise.Length; i++)
            noise[i] = (float)((rng.NextDouble() * 2.0 - 1.0) * 0.15);

        var rep = SpectralAnalyzer.Analyze(noise, sr);
        Assert.True(rep.SpectralFlatness >= 0.45, $"Expected white noise flatness >= 0.45, got {rep.SpectralFlatness:F3}");
        Assert.True(rep.VoicedFrameRatio < 0.05);
    }

    [Fact]
    public async Task T2_F16_SelfCheck_CreateRunScratchDir_ProducesDistinctDirsInSameMillisecond()
    {
        var dir1 = TestEnvironment.CreateRunScratchDir("cache_recover_t3");
        var dir2 = TestEnvironment.CreateRunScratchDir("cache_recover_t3");
        try
        {
            Assert.NotEqual(dir1, dir2);
            Assert.True(Directory.Exists(dir1));
            Assert.True(Directory.Exists(dir2));
            Assert.True(Path.GetFileName(dir1).Length > 32, "Expected GUID suffix preserved without 32-char truncation.");
        }
        finally
        {
            await TestEnvironment.DeleteDirectoryRecursiveAsync(dir1);
            await TestEnvironment.DeleteDirectoryRecursiveAsync(dir2);
        }
    }

    [Fact]
    public void T2_F16_SelfCheck_GapBeforeSpeechMs_MeasuresStaticGapAccurately()
    {
        const int sr = 44100;
        int introSamples = (int)(0.25 * sr);  // 250 ms @ 2524 Hz
        int gapSamples = (int)(0.50 * sr);    // 500 ms @ -36 dBFS static
        int speechSamples = (int)(0.80 * sr); // 800 ms @ -19 dBFS speech proxy
        int postSamples = (int)(0.04 * sr);
        int outroSamples = (int)(0.25 * sr);  // 250 ms @ 2475 Hz

        var samples = new float[introSamples + gapSamples + speechSamples + postSamples + outroSamples];
        double qAmp = Math.Pow(10.0, -23.0 / 20.0) * Math.Sqrt(2.0);
        for (int i = 0; i < introSamples; i++)
            samples[i] = (float)(qAmp * Math.Sin(2.0 * Math.PI * 2524.0 * i / sr));

        var rng = new Random(42);
        double staticRms = Math.Pow(10.0, -36.0 / 20.0);
        // Generate -36 dBFS noise across gap + post gap
        for (int i = introSamples; i < introSamples + gapSamples; i++)
            samples[i] = (float)((rng.NextDouble() * 2.0 - 1.0) * Math.Sqrt(3.0) * staticRms);

        // Speech proxy at -19 dBFS (fundamental 150 Hz + harmonics in 300-2500 Hz)
        int speechStart = introSamples + gapSamples;
        for (int i = 0; i < speechSamples; i++)
        {
            double t = (double)i / sr;
            double v = 0.08 * Math.Sin(2.0 * Math.PI * 450.0 * t)
                     + 0.07 * Math.Sin(2.0 * Math.PI * 900.0 * t)
                     + 0.05 * Math.Sin(2.0 * Math.PI * 1350.0 * t);
            samples[speechStart + i] = (float)v;
        }

        int outroStart = samples.Length - outroSamples;
        for (int i = 0; i < outroSamples; i++)
            samples[outroStart + i] = (float)(qAmp * Math.Sin(2.0 * Math.PI * 2475.0 * i / sr));

        var rep = SpectralAnalyzer.Analyze(samples, sr);
        Assert.True(rep.IntroQuindar.Detected, "Intro Quindar must be detected.");
        Assert.True(rep.IntroQuindar.GapBeforeSpeechMs >= 250.0,
            $"Expected GapBeforeSpeechMs >= 250 ms for 500 ms -36 dBFS static gap, got {rep.IntroQuindar.GapBeforeSpeechMs:F1} ms.");
    }

    [Fact]
    public void T2_F16_SelfCheck_GreenInterWordPauses_YieldZeroMicroDropouts()
    {
        const int sr = 44100;
        int introSamples = (int)(0.25 * sr);
        int preGap = (int)(0.04 * sr);
        int wordLen = (int)(0.35 * sr);
        int pauseLen = (int)(0.10 * sr);
        int wordsTotal = 4 * wordLen + 3 * pauseLen;
        int postGap = (int)(0.04 * sr);
        int outroSamples = (int)(0.25 * sr);

        var samples = new float[introSamples + preGap + wordsTotal + postGap + outroSamples];
        double qAmp = Math.Pow(10.0, -23.0 / 20.0) * Math.Sqrt(2.0);
        for (int i = 0; i < introSamples; i++)
            samples[i] = (float)(qAmp * Math.Sin(2.0 * Math.PI * 2524.0 * i / sr));

        // Fill body with -36 dBFS Green hiss floor
        var rng = new Random(77);
        double staticRms = Math.Pow(10.0, -36.0 / 20.0);
        int bodyStart = introSamples;
        int bodyEnd = samples.Length - outroSamples;
        for (int i = bodyStart; i < bodyEnd; i++)
            samples[i] = (float)((rng.NextDouble() * 2.0 - 1.0) * Math.Sqrt(3.0) * staticRms);

        // Add 4 multi-word active speech segments (-19 dBFS) separated by 100 ms -36 dBFS pauses
        int cursor = introSamples + preGap;
        for (int w = 0; w < 4; w++)
        {
            for (int i = 0; i < wordLen; i++)
            {
                double t = (double)i / sr;
                double v = 0.08 * Math.Sin(2.0 * Math.PI * 450.0 * t)
                         + 0.07 * Math.Sin(2.0 * Math.PI * 900.0 * t)
                         + 0.05 * Math.Sin(2.0 * Math.PI * 1350.0 * t);
                samples[cursor + i] += (float)v;
            }
            cursor += wordLen + pauseLen;
        }

        int outroStart = samples.Length - outroSamples;
        for (int i = 0; i < outroSamples; i++)
            samples[outroStart + i] = (float)(qAmp * Math.Sin(2.0 * Math.PI * 2475.0 * i / sr));

        var rep = SpectralAnalyzer.Analyze(samples, sr);
        Assert.InRange(rep.NoiseFloorDbfs, -60.0, -28.0);
        Assert.Equal(0, rep.MicroDropoutCount);
    }

    [Fact]
    public void T2_F16_SelfCheck_ProbePing80msPulses_DoNotTriggerDualQuindar()
    {
        const int sr = 44100;
        int pulseSamples = (int)(0.080 * sr); // 80 ms pulse
        int gapSamples = (int)(0.055 * sr);   // 55 ms gap
        double[] freqs = [2524.0, 2500.0, 2475.0];

        var samples = new float[3 * pulseSamples + 2 * gapSamples];
        int pos = 0;
        for (int p = 0; p < freqs.Length; p++)
        {
            for (int i = 0; i < pulseSamples; i++)
                samples[pos + i] = (float)(0.25 * Math.Sin(2.0 * Math.PI * freqs[p] * i / sr));
            pos += pulseSamples + gapSamples;
        }

        var rep = SpectralAnalyzer.Analyze(samples, sr);
        Assert.False(rep.IntroQuindar.Detected && rep.OutroQuindar.Detected,
            $"80 ms probe ping pulses falsely triggered dual Quindar detection (Intro={rep.IntroQuindar.Detected}, Outro={rep.OutroQuindar.Detected}).");
    }
}
