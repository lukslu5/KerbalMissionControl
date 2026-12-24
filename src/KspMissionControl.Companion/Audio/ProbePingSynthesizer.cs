using System;
using KspMissionControl.Contracts;

namespace KspMissionControl.Companion.Audio;

public enum ProbeSignalKind
{
    TelemetryPing = 0,
    SstvPreamble = 1
}

public static class ProbePingSynthesizer
{
    private const double ProbeHighPassHz = 350.0;
    private const double ProbeLowPassHz = 2800.0;

    public static float[] Synthesize(
        ProbeSignalKind kind,
        CommNetState commNetState,
        int seed,
        double targetRmsDbfs = -19.0)
    {
        if (commNetState == CommNetState.NoSignal)
        {
            return Array.Empty<float>();
        }

        if (commNetState == CommNetState.PlasmaBlackout)
        {
            return KerbaleseDsp.ApplyCommNetDegradation(
                ReadOnlySpan<float>.Empty,
                CommNetState.PlasmaBlackout,
                seed,
                ProbeHighPassHz,
                ProbeLowPassHz);
        }

        float[] raw = kind switch
        {
            ProbeSignalKind.TelemetryPing => GenerateTelemetryPingRaw(seed),
            ProbeSignalKind.SstvPreamble => GenerateSstvPreambleRaw(seed),
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unsupported probe signal kind.")
        };

        float[] filtered = KerbaleseDsp.ApplyBandpassAndSaturation(
            raw,
            hpHz: ProbeHighPassHz,
            lpHz: ProbeLowPassHz,
            drive: 1.2);

        float[] normalized = KerbaleseDsp.NormalizeRmsAndLimit(filtered, targetRmsDbfs, 0.95f);

        return KerbaleseDsp.ApplyCommNetDegradation(
            normalized,
            commNetState,
            seed,
            ProbeHighPassHz,
            ProbeLowPassHz);
    }

    private static float[] GenerateTelemetryPingRaw(int seed)
    {
        var rng = new KerbaleseDsp.XorShift64(seed ^ 0x7E1E);
        int pulseCount = 2 + rng.NextInt(0, 3); // 2..4 pulses

        int[] pulseSamples = new int[pulseCount];
        int[] gapSamples = new int[pulseCount - 1];
        double[] freqs = new double[pulseCount];

        int totalLen = 0;
        for (int p = 0; p < pulseCount; p++)
        {
            int durMs = rng.NextInt(55, 131); // 55..130 ms
            pulseSamples[p] = (int)Math.Round(durMs * 0.001 * KerbaleseDsp.SampleRate);
            freqs[p] = rng.NextInt(1150, 2601); // 1150..2600 Hz (comfortably inside 1100–2800 Hz)
            totalLen += pulseSamples[p];

            if (p < pulseCount - 1)
            {
                int gapMs = rng.NextInt(45, 76); // 45..75 ms
                gapSamples[p] = (int)Math.Round(gapMs * 0.001 * KerbaleseDsp.SampleRate);
                totalLen += gapSamples[p];
            }
        }

        bool addTail = pulseCount == 2 || rng.NextInt(0, 2) == 1;
        int decayTailSamples = addTail ? (int)(0.18 * KerbaleseDsp.SampleRate) : 0; // 180 ms decay tail
        totalLen += decayTailSamples;

        float[] buf = new float[totalLen];
        const int fadeSamples = 265; // 6 ms Hann attack/release
        int writePos = 0;
        double phase = 0.0;

        for (int p = 0; p < pulseCount; p++)
        {
            int len = pulseSamples[p];
            double phaseInc = 2.0 * Math.PI * freqs[p] / KerbaleseDsp.SampleRate;
            bool isFinalWithTail = (p == pulseCount - 1) && decayTailSamples > 0;
            int fi = Math.Min(fadeSamples, len / 2);
            int fo = isFinalWithTail ? 0 : Math.Min(fadeSamples, len / 2);

            for (int i = 0; i < len; i++)
            {
                double env = 1.0;
                if (i < fi)
                {
                    env = 0.5 * (1.0 - Math.Cos(Math.PI * i / fi));
                }
                else if (fo > 0 && len - 1 - i < fo)
                {
                    int rem = len - 1 - i;
                    env = 0.5 * (1.0 - Math.Cos(Math.PI * rem / fo));
                }

                buf[writePos + i] = (float)(0.8 * env * Math.Sin(phase));
                phase += phaseInc;
            }
            writePos += len;

            if (isFinalWithTail)
            {
                for (int i = 0; i < decayTailSamples; i++)
                {
                    double t = (double)i / KerbaleseDsp.SampleRate;
                    double env = Math.Exp(-t / 0.055);
                    if (decayTailSamples - 1 - i < 220)
                    {
                        env *= 0.5 * (1.0 - Math.Cos(Math.PI * (decayTailSamples - 1 - i) / 220.0));
                    }
                    buf[writePos + i] = (float)(0.8 * env * Math.Sin(phase));
                    phase += phaseInc;
                }
                writePos += decayTailSamples;
            }
            else if (p < pulseCount - 1)
            {
                writePos += gapSamples[p];
            }
        }

        return buf;
    }

    private static float[] GenerateSstvPreambleRaw(int seed)
    {
        var rng = new KerbaleseDsp.XorShift64(seed ^ 0x557F);
        double[] dataPalette = { 1500.0, 1700.0, 1900.0, 2100.0, 2300.0 };

        // 120 ms sync (1200 Hz) + 160 ms leader (1900 Hz) + 10 * 40 ms symbols + 120 ms stop sync (1200 Hz) = 0.80 s
        int syncSamples = (int)(0.120 * KerbaleseDsp.SampleRate);
        int leaderSamples = (int)(0.160 * KerbaleseDsp.SampleRate);
        int symbolSamples = (int)(0.040 * KerbaleseDsp.SampleRate);
        const int numSymbols = 10;

        int totalLen = syncSamples + leaderSamples + numSymbols * symbolSamples + syncSamples;
        float[] buf = new float[totalLen];

        int pos = 0;
        double phase = 0.0;

        WriteSegment(buf, ref pos, ref phase, 1200.0, syncSamples);
        WriteSegment(buf, ref pos, ref phase, 1900.0, leaderSamples);

        for (int s = 0; s < numSymbols; s++)
        {
            double freq = dataPalette[rng.NextInt(0, dataPalette.Length)];
            WriteSegment(buf, ref pos, ref phase, freq, symbolSamples);
        }

        WriteSegment(buf, ref pos, ref phase, 1200.0, syncSamples);
        KerbaleseDsp.ApplyRaisedCosineFades(buf, fadeInSamples: 441, fadeOutSamples: 441); // 10 ms edge fades
        return buf;
    }

    private static void WriteSegment(float[] buf, ref int pos, ref double phase, double freqHz, int count)
    {
        double phaseInc = 2.0 * Math.PI * freqHz / KerbaleseDsp.SampleRate;
        for (int i = 0; i < count; i++)
        {
            buf[pos++] = (float)(0.8 * Math.Sin(phase));
            phase += phaseInc;
        }
    }
}
