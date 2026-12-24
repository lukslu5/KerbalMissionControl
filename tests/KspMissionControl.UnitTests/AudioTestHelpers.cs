using System;
using System.Numerics;
using KspMissionControl.Companion.Audio;

namespace KspMissionControl.UnitTests;

internal static class AudioTestHelpers
{
    public const int SampleRate = KerbaleseDsp.SampleRate;

    public static void Radix2Fft(Complex[] buffer)
    {
        int n = buffer.Length;
        if (n == 0 || (n & (n - 1)) != 0)
        {
            throw new ArgumentException("FFT length must be a power of 2.", nameof(buffer));
        }

        // Bit-reversal permutation
        int j = 0;
        for (int i = 1; i < n; i++)
        {
            int bit = n >> 1;
            while ((j & bit) != 0)
            {
                j ^= bit;
                bit >>= 1;
            }
            j ^= bit;
            if (i < j)
            {
                (buffer[i], buffer[j]) = (buffer[j], buffer[i]);
            }
        }

        for (int len = 2; len <= n; len <<= 1)
        {
            double angle = -2.0 * Math.PI / len;
            Complex wLen = new(Math.Cos(angle), Math.Sin(angle));
            for (int i = 0; i < n; i += len)
            {
                Complex w = Complex.One;
                int half = len >> 1;
                for (int k = 0; k < half; k++)
                {
                    Complex u = buffer[i + k];
                    Complex v = buffer[i + k + half] * w;
                    buffer[i + k] = u + v;
                    buffer[i + k + half] = u - v;
                    w *= wLen;
                }
            }
        }
    }

    public static double[] ComputeWelchPsd(ReadOnlySpan<float> samples, int fftSize = 4096, int hop = 2048)
    {
        int bins = fftSize / 2 + 1;
        double[] psd = new double[bins];
        if (samples.Length == 0)
        {
            return psd;
        }

        double[] window = new double[fftSize];
        double winNorm = 0.0;
        for (int i = 0; i < fftSize; i++)
        {
            double w = 0.5 * (1.0 - Math.Cos(2.0 * Math.PI * i / (fftSize - 1)));
            window[i] = w;
            winNorm += w * w;
        }

        Complex[] frame = new Complex[fftSize];
        int segments = 0;
        int start = 0;

        do
        {
            Array.Clear(frame, 0, fftSize);
            int avail = Math.Min(fftSize, samples.Length - start);
            for (int i = 0; i < avail; i++)
            {
                frame[i] = new Complex(samples[start + i] * window[i], 0.0);
            }

            Radix2Fft(frame);
            for (int b = 0; b < bins; b++)
            {
                double mag2 = frame[b].Magnitude;
                mag2 *= mag2;
                double scale = (b == 0 || b == bins - 1) ? 1.0 : 2.0;
                psd[b] += scale * mag2 / winNorm;
            }

            segments++;
            start += hop;
        }
        while (start + fftSize <= samples.Length);

        for (int b = 0; b < bins; b++)
        {
            psd[b] /= segments;
        }

        return psd;
    }

    public static double EstimatePeakFrequencyHz(ReadOnlySpan<float> samples, int sampleRate = SampleRate)
    {
        const int fftSize = 16384;
        Complex[] frame = new Complex[fftSize];
        int len = Math.Min(fftSize, samples.Length);
        if (len < 16)
        {
            return 0.0;
        }

        for (int i = 0; i < len; i++)
        {
            double w = 0.5 * (1.0 - Math.Cos(2.0 * Math.PI * i / (len - 1)));
            frame[i] = new Complex(samples[i] * w, 0.0);
        }

        Radix2Fft(frame);

        int maxBin = 1;
        double maxMag = 0.0;
        int nyquistBin = fftSize / 2;
        for (int b = 1; b < nyquistBin - 1; b++)
        {
            double mag = frame[b].Magnitude;
            if (mag > maxMag)
            {
                maxMag = mag;
                maxBin = b;
            }
        }

        // Parabolic interpolation in log-magnitude domain
        double y0 = Math.Log(Math.Max(1e-18, frame[maxBin - 1].Magnitude));
        double y1 = Math.Log(Math.Max(1e-18, frame[maxBin].Magnitude));
        double y2 = Math.Log(Math.Max(1e-18, frame[maxBin + 1].Magnitude));
        double denom = y0 - 2.0 * y1 + y2;
        double delta = Math.Abs(denom) > 1e-12 ? 0.5 * (y0 - y2) / denom : 0.0;
        delta = Math.Clamp(delta, -0.5, 0.5);

        return (maxBin + delta) * sampleRate / fftSize;
    }

    public static double ComputeSpectralCentroidHz(double[] psd, int sampleRate = SampleRate)
    {
        int fftSize = (psd.Length - 1) * 2;
        double weighted = 0.0;
        double total = 0.0;
        for (int b = 1; b < psd.Length; b++)
        {
            double hz = (double)b * sampleRate / fftSize;
            weighted += hz * psd[b];
            total += psd[b];
        }
        return total > 0 ? weighted / total : 0.0;
    }

    public static (double Lt300, double Pass300To3000, double Gt3000, double Gt5000, double RelGt3kDb, double Gt1000)
        ComputeBandEnergyFractions(double[] psd, int sampleRate = SampleRate)
    {
        int fftSize = (psd.Length - 1) * 2;
        double total = 0.0;
        double lt300 = 0.0;
        double pass = 0.0;
        double gt3000 = 0.0;
        double gt5000 = 0.0;
        double gt1000 = 0.0;

        for (int b = 1; b < psd.Length; b++)
        {
            double hz = (double)b * sampleRate / fftSize;
            double e = psd[b];
            total += e;
            if (hz < 300.0)
            {
                lt300 += e;
            }
            else if (hz <= 3000.0)
            {
                pass += e;
            }
            else
            {
                gt3000 += e;
                if (hz > 5000.0)
                {
                    gt5000 += e;
                }
            }

            if (hz > 1000.0)
            {
                gt1000 += e;
            }
        }

        if (total <= 1e-20)
        {
            return (0, 0, 0, 0, -120.0, 0);
        }

        double relGt3kDb = 10.0 * Math.Log10(Math.Max(1e-20, gt3000) / Math.Max(1e-20, pass));
        return (lt300 / total, pass / total, gt3000 / total, gt5000 / total, relGt3kDb, gt1000 / total);
    }

    public static double ComputeRmsDbfs(ReadOnlySpan<float> samples)
    {
        if (samples.Length == 0)
        {
            return double.NegativeInfinity;
        }
        double sumSq = 0.0;
        for (int i = 0; i < samples.Length; i++)
        {
            double v = samples[i];
            sumSq += v * v;
        }
        double rms = Math.Sqrt(sumSq / samples.Length);
        return 20.0 * Math.Log10(Math.Max(1e-12, rms));
    }

    public static double ComputeActiveRmsDbfs(ReadOnlySpan<float> samples)
    {
        if (samples.Length == 0)
        {
            return double.NegativeInfinity;
        }

        const int frameLen = 441;
        int frames = Math.Max(1, (samples.Length + frameLen - 1) / frameLen);
        double[] frameRms = new double[frames];
        double maxRms = 0.0;
        for (int f = 0; f < frames; f++)
        {
            int start = f * frameLen;
            int end = Math.Min(samples.Length, start + frameLen);
            double sumSq = 0.0;
            for (int i = start; i < end; i++)
            {
                double v = samples[i];
                sumSq += v * v;
            }
            double rms = Math.Sqrt(sumSq / (end - start));
            frameRms[f] = rms;
            if (rms > maxRms)
            {
                maxRms = rms;
            }
        }

        double thresh = maxRms * 0.05;
        double activeSumSq = 0.0;
        int count = 0;
        for (int f = 0; f < frames; f++)
        {
            if (frameRms[f] >= thresh)
            {
                int start = f * frameLen;
                int end = Math.Min(samples.Length, start + frameLen);
                for (int i = start; i < end; i++)
                {
                    double v = samples[i];
                    activeSumSq += v * v;
                }
                count += end - start;
            }
        }

        double finalRms = count > 0 ? Math.Sqrt(activeSumSq / count) : 1e-12;
        return 20.0 * Math.Log10(Math.Max(1e-12, finalRms));
    }

    public static float ComputePeakAbs(ReadOnlySpan<float> samples)
    {
        float peak = 0f;
        for (int i = 0; i < samples.Length; i++)
        {
            float abs = Math.Abs(samples[i]);
            if (abs > peak)
            {
                peak = abs;
            }
        }
        return peak;
    }

    public static float[] GenerateSine(double freqHz, double durationSec, float amplitude = 0.5f, int sampleRate = SampleRate)
    {
        int len = (int)Math.Round(durationSec * sampleRate);
        float[] buf = new float[len];
        for (int i = 0; i < len; i++)
        {
            buf[i] = amplitude * MathF.Sin(2f * MathF.PI * (float)freqHz * i / sampleRate);
        }
        return buf;
    }

    public static float[] GenerateLinearChirp(double startHz, double endHz, double durationSec, float amplitude = 0.4f, int sampleRate = SampleRate)
    {
        int len = (int)Math.Round(durationSec * sampleRate);
        float[] buf = new float[len];
        double phase = 0.0;
        for (int i = 0; i < len; i++)
        {
            double u = (double)i / Math.Max(1, len - 1);
            double f = startHz + (endHz - startHz) * u;
            buf[i] = (float)(amplitude * Math.Sin(phase));
            phase += 2.0 * Math.PI * f / sampleRate;
        }
        return buf;
    }

    public static float[] GenerateHarmonicSpeech(double f0Hz, double durationSec, int maxHarmonic = 12, int sampleRate = SampleRate)
    {
        int len = (int)Math.Round(durationSec * sampleRate);
        float[] buf = new float[len];
        for (int i = 0; i < len; i++)
        {
            double t = (double)i / sampleRate;
            double syllableEnv = 0.6 + 0.4 * Math.Sin(2.0 * Math.PI * 3.2 * t);
            double sum = 0.0;
            for (int h = 1; h <= maxHarmonic; h++)
            {
                double f = f0Hz * h;
                if (f >= sampleRate * 0.45)
                {
                    break;
                }
                sum += (1.0 / h) * Math.Sin(2.0 * Math.PI * f * t);
            }
            buf[i] = (float)(0.25 * syllableEnv * sum);
        }
        return buf;
    }

    public static float[] GenerateWhiteNoise(double durationSec, int seed = 999, float amplitude = 0.5f, int sampleRate = SampleRate)
    {
        int len = (int)Math.Round(durationSec * sampleRate);
        float[] buf = new float[len];
        var rng = new Random(seed);
        for (int i = 0; i < len; i++)
        {
            buf[i] = amplitude * (float)(rng.NextDouble() * 2.0 - 1.0);
        }
        return buf;
    }
}
