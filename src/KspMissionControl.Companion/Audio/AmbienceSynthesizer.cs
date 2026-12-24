using System;

namespace KspMissionControl.Companion.Audio;

public static class AmbienceSynthesizer
{
    public static float[] SynthesizeCabinAmbience(
        double durationSeconds = 8.0,
        int seed = 777,
        double targetRmsDbfs = -24.0)
    {
        if (durationSeconds < 1.0 || durationSeconds > 120.0)
        {
            throw new ArgumentOutOfRangeException(nameof(durationSeconds), durationSeconds, "Duration must be between 1.0 and 120.0 seconds.");
        }

        int totalSamples = (int)Math.Round(durationSeconds * KerbaleseDsp.SampleRate);
        int crossfadeSamples = Math.Min(22050, totalSamples / 4); // 0.5 s equal-power loop crossfade
        const int warmupSamples = 4410; // 100 ms filter warmup

        int genLen = warmupSamples + totalSamples + crossfadeSamples;
        var rng = new KerbaleseDsp.XorShift64(seed ^ 0xA3B1E);

        // 2nd-order Butterworth HPF @ 24 Hz (Q = 1/sqrt(2))
        var hpf = KerbaleseDsp.BiquadSection.CreateHighPass(24.0, 0.7071067811865475, KerbaleseDsp.SampleRate);
        // 4th-order Butterworth LPF @ 200 Hz (Q1 = 0.541196100146197, Q2 = 1.3065629648763766)
        var lpf1 = KerbaleseDsp.BiquadSection.CreateLowPass(200.0, 0.541196100146197, KerbaleseDsp.SampleRate);
        var lpf2 = KerbaleseDsp.BiquadSection.CreateLowPass(200.0, 1.3065629648763766, KerbaleseDsp.SampleRate);

        double[] bed = new double[totalSamples + crossfadeSamples];
        for (int i = 0; i < genLen; i++)
        {
            double n = rng.NextSignedDouble();
            n = hpf.Process(n);
            n = lpf1.Process(n);
            n = lpf2.Process(n);

            if (i >= warmupSamples)
            {
                int idx = i - warmupSamples;
                double t = (double)idx / KerbaleseDsp.SampleRate;
                double lfo = 0.85 + 0.15 * Math.Sin(2.0 * Math.PI * 0.25 * t);
                double harmonics =
                    0.14 * Math.Sin(2.0 * Math.PI * 55.0 * t) +
                    0.07 * Math.Sin(2.0 * Math.PI * 110.0 * t) +
                    0.03 * Math.Sin(2.0 * Math.PI * 165.0 * t);

                bed[idx] = n * 1.8 + harmonics * lfo * 0.25;
            }
        }

        // Equal-power loop crossfade: blend tail [totalSamples .. totalSamples + crossfadeSamples)
        // smoothly into start [0 .. crossfadeSamples) so sample N-1 wraps cleanly into sample 0.
        float[] looped = new float[totalSamples];
        for (int i = 0; i < totalSamples; i++)
        {
            looped[i] = (float)bed[i];
        }

        for (int i = 0; i < crossfadeSamples; i++)
        {
            double u = (double)i / crossfadeSamples;
            double fadeInStart = Math.Sin(0.5 * Math.PI * u);
            double fadeOutTail = Math.Cos(0.5 * Math.PI * u);
            looped[i] = (float)(bed[i] * fadeInStart + bed[totalSamples + i] * fadeOutTail);
        }

        return KerbaleseDsp.NormalizeRmsAndLimit(looped, targetRmsDbfs, 0.95f);
    }
}
