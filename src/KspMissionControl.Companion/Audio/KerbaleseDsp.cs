using System;
using System.Collections.Generic;
using KspMissionControl.Contracts;

namespace KspMissionControl.Companion.Audio;

public enum ReversalMode
{
    WordChunks = 0,
    WholeUtterance = 1
}

public sealed record KerbaleseDspOptions(
    double PitchShiftSemitones,
    ReversalMode ReversalMode = ReversalMode.WordChunks,
    CommNetState CommNetState = CommNetState.Green,
    bool EnableQuindar = true,
    double HighPassHz = 350.0,
    double LowPassHz = 2550.0,
    double SaturationDrive = 1.8,
    double TargetVoiceRmsDbfs = -19.0,
    double QuindarRmsDbfs = -23.0,
    int Seed = 1337
)
{
    public static KerbaleseDspOptions ForSpeaker(
        SpeakerRole role,
        string? speakerName = null,
        CommNetState commNetState = CommNetState.Green,
        int seed = 1337,
        ReversalMode reversalMode = ReversalMode.WordChunks)
    {
        if (role == SpeakerRole.MissionControl)
        {
            return new KerbaleseDspOptions(
                PitchShiftSemitones: 0.8,
                ReversalMode: reversalMode,
                CommNetState: commNetState,
                EnableQuindar: true,
                HighPassHz: 350.0,
                LowPassHz: 2550.0,
                Seed: seed);
        }

        if (role == SpeakerRole.Probe)
        {
            return new KerbaleseDspOptions(
                PitchShiftSemitones: 0.0,
                ReversalMode: reversalMode,
                CommNetState: commNetState,
                EnableQuindar: false,
                HighPassHz: 350.0,
                LowPassHz: 2800.0,
                SaturationDrive: 1.2,
                Seed: seed);
        }

        string lower = (speakerName ?? string.Empty).Trim().ToLowerInvariant();
        if (lower.Contains("jeb"))
        {
            return new KerbaleseDspOptions(3.5, reversalMode, commNetState, true, 350.0, 2550.0, Seed: seed);
        }
        if (lower.Contains("val"))
        {
            return new KerbaleseDspOptions(4.8, reversalMode, commNetState, true, 350.0, 2650.0, Seed: seed);
        }
        if (lower.Contains("bob"))
        {
            return new KerbaleseDspOptions(3.8, reversalMode, commNetState, true, 350.0, 2550.0, Seed: seed);
        }
        if (lower.Contains("bill"))
        {
            return new KerbaleseDspOptions(4.2, reversalMode, commNetState, true, 350.0, 2550.0, Seed: seed);
        }

        double defaultSemitones = role switch
        {
            SpeakerRole.KerbalScientist => 3.8,
            SpeakerRole.KerbalEngineer => 4.2,
            _ => 4.0
        };

        return new KerbaleseDspOptions(
            PitchShiftSemitones: defaultSemitones,
            ReversalMode: reversalMode,
            CommNetState: commNetState,
            EnableQuindar: true,
            HighPassHz: 350.0,
            LowPassHz: 2550.0,
            Seed: seed);
    }
}

public static class KerbaleseDsp
{
    public const int SampleRate = 44100;

    private static readonly double[] Butterworth6Qs =
    {
        0.5176380902050415,
        0.7071067811865475,
        1.9318516525781366
    };

    public static float[] ProcessVoice(ReadOnlySpan<float> input, int inputSampleRate, KerbaleseDspOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (inputSampleRate < 8000 || inputSampleRate > 192000)
        {
            throw new ArgumentOutOfRangeException(nameof(inputSampleRate), inputSampleRate, "Sample rate must be between 8000 and 192000 Hz.");
        }

        if (options.CommNetState == CommNetState.NoSignal)
        {
            return Array.Empty<float>();
        }

        if (options.CommNetState == CommNetState.PlasmaBlackout)
        {
            return ApplyCommNetDegradation(ReadOnlySpan<float>.Empty, CommNetState.PlasmaBlackout, options.Seed, options.HighPassHz, options.LowPassHz);
        }

        if (input.Length == 0)
        {
            return Array.Empty<float>();
        }

        float[] resampled = ResampleTo44100(input, inputSampleRate);
        float[] trimmed = TrimSilence(resampled);
        if (trimmed.Length == 0)
        {
            return Array.Empty<float>();
        }

        float[] reversed = ReverseKerbalese(trimmed, options.ReversalMode);
        float[] pitched = PitchShiftWsola(reversed, options.PitchShiftSemitones);
        float[] filtered = ApplyBandpassAndSaturation(pitched, options.HighPassHz, options.LowPassHz, options.SaturationDrive);
        float[] normalized = NormalizeRmsAndLimit(filtered, options.TargetVoiceRmsDbfs, 0.95f);
        float[] degraded = ApplyCommNetDegradation(normalized, options.CommNetState, options.Seed, options.HighPassHz, options.LowPassHz);

        if (options.EnableQuindar)
        {
            return FrameWithQuindar(degraded, options.CommNetState, options.QuindarRmsDbfs, options.Seed);
        }

        return degraded;
    }

    public static float[] ResampleTo44100(ReadOnlySpan<float> input, int inputSampleRate)
    {
        if (inputSampleRate < 8000 || inputSampleRate > 192000)
        {
            throw new ArgumentOutOfRangeException(nameof(inputSampleRate), inputSampleRate, "Sample rate must be between 8000 and 192000 Hz.");
        }

        if (input.Length == 0)
        {
            return Array.Empty<float>();
        }

        float[] clean = SanitizeCopy(input);
        if (inputSampleRate == SampleRate)
        {
            return clean;
        }

        double nyquistSafeCutoff = Math.Min(inputSampleRate, SampleRate) * 0.45;
        if (inputSampleRate > SampleRate)
        {
            // Anti-aliasing 2nd-order Butterworth LPF at source sample rate before downsampling.
            var antiAlias = BiquadSection.CreateLowPass(nyquistSafeCutoff, 0.7071067811865475, inputSampleRate);
            for (int i = 0; i < clean.Length; i++)
            {
                clean[i] = (float)antiAlias.Process(clean[i]);
            }
        }

        double ratio = (double)inputSampleRate / SampleRate;
        int outLen = Math.Max(1, (int)Math.Round(clean.Length / ratio));
        float[] output = new float[outLen];
        for (int i = 0; i < outLen; i++)
        {
            output[i] = SampleCatmullRom(clean, i * ratio);
        }

        if (inputSampleRate < SampleRate)
        {
            // Anti-imaging 2nd-order Butterworth LPF at 44100 Hz after upsampling.
            var antiImage = BiquadSection.CreateLowPass(nyquistSafeCutoff, 0.7071067811865475, SampleRate);
            for (int i = 0; i < output.Length; i++)
            {
                output[i] = (float)antiImage.Process(output[i]);
            }
        }

        return output;
    }

    public static float[] TrimSilence(ReadOnlySpan<float> input, double thresholdLinear = 1e-7, int padSamples = 661)
    {
        if (input.Length == 0)
        {
            return Array.Empty<float>();
        }

        float[] clean = SanitizeCopy(input);
        float maxAbs = 0f;
        for (int i = 0; i < clean.Length; i++)
        {
            float abs = Math.Abs(clean[i]);
            if (abs > maxAbs)
            {
                maxAbs = abs;
            }
        }

        if (maxAbs < 1e-7f)
        {
            return Array.Empty<float>();
        }

        const int blockSize = 441; // 10 ms at 44.1 kHz
        int numBlocks = (clean.Length + blockSize - 1) / blockSize;
        double[] blockRms = new double[numBlocks];
        double peakBlockRms = 0.0;

        for (int b = 0; b < numBlocks; b++)
        {
            int start = b * blockSize;
            int end = Math.Min(clean.Length, start + blockSize);
            int count = end - start;

            double blockSum = 0.0;
            for (int i = start; i < end; i++)
            {
                blockSum += clean[i];
            }
            double blockMean = blockSum / count;

            double sumSq = 0.0;
            for (int i = start; i < end; i++)
            {
                double v = clean[i] - blockMean;
                sumSq += v * v;
            }

            double rms = Math.Sqrt(sumSq / count);
            blockRms[b] = rms;
            if (rms > peakBlockRms)
            {
                peakBlockRms = rms;
            }
        }

        double minFloor = Math.Max(1e-7, thresholdLinear);
        double effectiveThresh = Math.Max(minFloor, peakBlockRms * 0.03);

        int firstBlock = -1;
        int lastBlock = -1;
        for (int b = 0; b < numBlocks; b++)
        {
            if (blockRms[b] >= effectiveThresh)
            {
                if (firstBlock < 0)
                {
                    firstBlock = b;
                }
                lastBlock = b;
            }
        }

        if (firstBlock < 0)
        {
            return Array.Empty<float>();
        }

        int safePad = Math.Max(0, padSamples);
        int startSample = Math.Max(0, firstBlock * blockSize - safePad);
        int endSample = Math.Min(clean.Length, (lastBlock + 1) * blockSize + safePad);
        int len = endSample - startSample;
        if (len <= 0)
        {
            return Array.Empty<float>();
        }

        float[] sliced = new float[len];
        Array.Copy(clean, startSample, sliced, 0, len);
        ApplyRaisedCosineFades(sliced, fadeInSamples: 220, fadeOutSamples: 220);
        return sliced;
    }

    public static float[] ReverseKerbalese(ReadOnlySpan<float> input, ReversalMode mode = ReversalMode.WordChunks)
    {
        if (input.Length == 0)
        {
            return Array.Empty<float>();
        }

        float[] clean = SanitizeCopy(input);
        if (mode == ReversalMode.WholeUtterance)
        {
            Array.Reverse(clean);
            ApplyRaisedCosineFades(clean, 220, 220);
            return clean;
        }

        const int blockSize = 441; // 10 ms
        int numBlocks = (clean.Length + blockSize - 1) / blockSize;
        if (numBlocks <= 12)
        {
            Array.Reverse(clean);
            ApplyRaisedCosineFades(clean, 220, 220);
            return clean;
        }

        double[] blockRms = new double[numBlocks];
        var activeRmsList = new List<double>(numBlocks);
        for (int b = 0; b < numBlocks; b++)
        {
            int start = b * blockSize;
            int end = Math.Min(clean.Length, start + blockSize);
            double sumSq = 0.0;
            for (int i = start; i < end; i++)
            {
                double v = clean[i];
                sumSq += v * v;
            }
            double rms = Math.Sqrt(sumSq / (end - start));
            blockRms[b] = rms;
            if (rms >= 0.002)
            {
                activeRmsList.Add(rms);
            }
        }

        if (activeRmsList.Count == 0)
        {
            Array.Reverse(clean);
            ApplyRaisedCosineFades(clean, 220, 220);
            return clean;
        }

        activeRmsList.Sort();
        double activeMedianRms = activeRmsList[activeRmsList.Count / 2];
        double silentThresh = Math.Max(0.004, activeMedianRms * 0.08);

        bool[] isSilent = new bool[numBlocks];
        for (int b = 0; b < numBlocks; b++)
        {
            isSilent[b] = blockRms[b] < silentThresh;
        }

        // Collect internal contiguous silent runs >= 6 frames (60 ms).
        var chunks = new List<(int StartSample, int EndSample)>();
        var gaps = new List<int>(); // silent gap sample count between chunk[k] and chunk[k+1]

        int idx = 0;
        while (idx < numBlocks && isSilent[idx])
        {
            idx++;
        }

        if (idx >= numBlocks)
        {
            Array.Reverse(clean);
            ApplyRaisedCosineFades(clean, 220, 220);
            return clean;
        }

        int currentChunkStartBlock = idx;
        while (idx < numBlocks)
        {
            if (isSilent[idx])
            {
                int silentStart = idx;
                while (idx < numBlocks && isSilent[idx])
                {
                    idx++;
                }
                int silentFrames = idx - silentStart;

                if (idx >= numBlocks)
                {
                    // Trailing silence: close current chunk at silentStart
                    int s0 = currentChunkStartBlock * blockSize;
                    int s1 = Math.Min(clean.Length, silentStart * blockSize);
                    if (s1 > s0)
                    {
                        chunks.Add((s0, s1));
                    }
                    currentChunkStartBlock = -1;
                    break;
                }

                if (silentFrames >= 6)
                {
                    int s0 = currentChunkStartBlock * blockSize;
                    int s1 = Math.Min(clean.Length, silentStart * blockSize);
                    if (s1 - s0 >= 1764) // >= 40 ms active chunk
                    {
                        chunks.Add((s0, s1));
                        int gapSamples = Math.Clamp(silentFrames * blockSize, 1764, 7938); // [40 ms, 180 ms]
                        gaps.Add(gapSamples);
                    }
                    // Advance past silent dip even when discarding <40 ms blips so silence isn't left un-clamped inside next chunk.
                    currentChunkStartBlock = idx;
                }
            }
            else
            {
                idx++;
            }
        }

        if (currentChunkStartBlock >= 0 && currentChunkStartBlock < numBlocks)
        {
            int s0 = currentChunkStartBlock * blockSize;
            int s1 = clean.Length;
            if (s1 > s0)
            {
                chunks.Add((s0, s1));
            }
        }

        if (chunks.Count <= 1)
        {
            Array.Reverse(clean);
            ApplyRaisedCosineFades(clean, 220, 220);
            return clean;
        }

        // Ensure gaps.Count == chunks.Count - 1
        while (gaps.Count >= chunks.Count)
        {
            gaps.RemoveAt(gaps.Count - 1);
        }

        int totalOutLen = 0;
        for (int c = 0; c < chunks.Count; c++)
        {
            totalOutLen += chunks[c].EndSample - chunks[c].StartSample;
            if (c < gaps.Count)
            {
                totalOutLen += gaps[c];
            }
        }

        float[] output = new float[totalOutLen];
        int writePos = 0;
        for (int c = 0; c < chunks.Count; c++)
        {
            int len = chunks[c].EndSample - chunks[c].StartSample;
            float[] chunkBuf = new float[len];
            Array.Copy(clean, chunks[c].StartSample, chunkBuf, 0, len);
            Array.Reverse(chunkBuf);
            ApplyRaisedCosineFades(chunkBuf, fadeInSamples: 353, fadeOutSamples: 353); // 8 ms Hann fades
            Array.Copy(chunkBuf, 0, output, writePos, len);
            writePos += len;

            if (c < gaps.Count)
            {
                writePos += gaps[c]; // zero-filled gap
            }
        }

        return output;
    }

    public static float[] PitchShiftWsola(ReadOnlySpan<float> input, double semitones)
    {
        if (input.Length == 0)
        {
            return Array.Empty<float>();
        }

        float[] clean = SanitizeCopy(input);
        if (!double.IsFinite(semitones) || clean.Length < 64)
        {
            return clean;
        }

        semitones = Math.Clamp(semitones, -24.0, 24.0);
        if (Math.Abs(semitones) < 1e-3)
        {
            return clean;
        }

        double pitchRatio = Math.Pow(2.0, semitones / 12.0);
        double stretchFactor = pitchRatio;
        int stretchLen = Math.Max(64, (int)Math.Round(clean.Length * stretchFactor));

        int winLen = clean.Length >= 2048 ? 2048 : Math.Max(64, (clean.Length / 4) * 2);
        int synHop = clean.Length >= 2048 ? 512 : Math.Max(16, winLen / 4);
        int maxDelta = clean.Length >= 2048 ? 441 : Math.Max(8, synHop / 2);
        int corrLen = clean.Length >= 2048 ? 1024 : Math.Max(32, winLen / 2);

        double[] window = new double[winLen];
        for (int i = 0; i < winLen; i++)
        {
            window[i] = 0.5 * (1.0 - Math.Cos(2.0 * Math.PI * (i + 0.5) / winLen));
        }

        double[] outAcc = new double[stretchLen + winLen];
        double[] winAcc = new double[stretchLen + winLen];

        // Frame 0 at synPos = 0, anaPos = 0
        OverlapAddFrame(clean, 0, outAcc, winAcc, 0, window);
        int prevAnaPos = 0;

        for (int synPos = synHop; synPos < stretchLen; synPos += synHop)
        {
            int idealAnaPos = (int)Math.Round(synPos / stretchFactor);
            int natAnaPos = prevAnaPos + synHop;

            int maxStart = Math.Max(0, clean.Length - corrLen);
            int clampedNat = Math.Clamp(natAnaPos, 0, maxStart);
            int searchMin = Math.Max(0, idealAnaPos - maxDelta);
            int searchMax = Math.Min(maxStart, idealAnaPos + maxDelta);

            int bestAnaPos = Math.Clamp(idealAnaPos, 0, Math.Max(0, clean.Length - 1));
            if (searchMax >= searchMin && clean.Length - clampedNat >= 32)
            {
                int effCorrLen = Math.Min(corrLen, clean.Length - clampedNat);
                double bestCorr = double.NegativeInfinity;
                int bestCoarse = searchMin;

                for (int cand = searchMin; cand <= searchMax; cand += 2)
                {
                    int cLen = Math.Min(effCorrLen, clean.Length - cand);
                    if (cLen < 32)
                    {
                        continue;
                    }
                    double corr = NormalizedCrossCorrelation(clean, clampedNat, cand, cLen);
                    if (corr > bestCorr)
                    {
                        bestCorr = corr;
                        bestCoarse = cand;
                    }
                }

                int fineMin = Math.Max(searchMin, bestCoarse - 2);
                int fineMax = Math.Min(searchMax, bestCoarse + 2);
                bestAnaPos = bestCoarse;
                for (int cand = fineMin; cand <= fineMax; cand++)
                {
                    int cLen = Math.Min(effCorrLen, clean.Length - cand);
                    if (cLen < 32)
                    {
                        continue;
                    }
                    double corr = NormalizedCrossCorrelation(clean, clampedNat, cand, cLen);
                    if (corr > bestCorr)
                    {
                        bestCorr = corr;
                        bestAnaPos = cand;
                    }
                }
            }

            OverlapAddFrame(clean, bestAnaPos, outAcc, winAcc, synPos, window);
            prevAnaPos = bestAnaPos;
        }

        float[] stretched = new float[stretchLen];
        for (int i = 0; i < stretchLen; i++)
        {
            stretched[i] = winAcc[i] > 1e-8 ? (float)(outAcc[i] / winAcc[i]) : 0f;
        }

        // Step 3b: Catmull-Rom cubic resample back to exact original length.
        float[] output = new float[clean.Length];
        for (int i = 0; i < clean.Length; i++)
        {
            output[i] = SampleCatmullRom(stretched, i * pitchRatio);
        }

        return output;
    }

    public static float[] ApplyBandpassAndSaturation(
        ReadOnlySpan<float> input,
        double hpHz = 350.0,
        double lpHz = 2550.0,
        double drive = 1.8)
    {
        if (input.Length == 0)
        {
            return Array.Empty<float>();
        }

        double[] buf = new double[input.Length];
        for (int i = 0; i < input.Length; i++)
        {
            float s = input[i];
            buf[i] = float.IsFinite(s) ? s : 0.0;
        }

        // 1. 6th-order Butterworth HPF
        if (hpHz > 0.0 && hpHz < SampleRate * 0.45)
        {
            var hpfStages = new[]
            {
                BiquadSection.CreateHighPass(hpHz, Butterworth6Qs[0], SampleRate),
                BiquadSection.CreateHighPass(hpHz, Butterworth6Qs[1], SampleRate),
                BiquadSection.CreateHighPass(hpHz, Butterworth6Qs[2], SampleRate)
            };

            for (int i = 0; i < buf.Length; i++)
            {
                double x = buf[i];
                x = hpfStages[0].Process(x);
                x = hpfStages[1].Process(x);
                x = hpfStages[2].Process(x);
                buf[i] = x;
            }
        }

        // 2. Pre-saturation active RMS normalization to 0.25 + soft tanh saturation
        if (drive > 1e-6)
        {
            double activeRms = ComputeActiveRms(buf);
            if (activeRms > 1e-9)
            {
                double preGain = 0.25 / activeRms;
                for (int i = 0; i < buf.Length; i++)
                {
                    double x = buf[i] * preGain;
                    buf[i] = Math.Tanh(drive * x) / drive;
                }
            }
        }

        // 3. 6th-order Butterworth LPF (crushes tanh odd harmonics > 3 kHz)
        float[] output = new float[buf.Length];
        if (lpHz > 0.0 && lpHz < SampleRate * 0.48)
        {
            var lpfStages = new[]
            {
                BiquadSection.CreateLowPass(lpHz, Butterworth6Qs[0], SampleRate),
                BiquadSection.CreateLowPass(lpHz, Butterworth6Qs[1], SampleRate),
                BiquadSection.CreateLowPass(lpHz, Butterworth6Qs[2], SampleRate)
            };

            for (int i = 0; i < buf.Length; i++)
            {
                double x = buf[i];
                x = lpfStages[0].Process(x);
                x = lpfStages[1].Process(x);
                x = lpfStages[2].Process(x);
                output[i] = (float)x;
            }
        }
        else
        {
            for (int i = 0; i < buf.Length; i++)
            {
                output[i] = (float)buf[i];
            }
        }

        return output;
    }

    public static float[] NormalizeRmsAndLimit(
        ReadOnlySpan<float> input,
        double targetRmsDbfs = -19.0,
        float maxPeak = 0.95f)
    {
        if (input.Length == 0)
        {
            return Array.Empty<float>();
        }

        double[] buf = new double[input.Length];
        for (int i = 0; i < input.Length; i++)
        {
            float s = input[i];
            buf[i] = float.IsFinite(s) ? s : 0.0;
        }

        double safeTargetDb = double.IsFinite(targetRmsDbfs) ? Math.Clamp(targetRmsDbfs, -80.0, 0.0) : -19.0;
        double targetLinear = Math.Pow(10.0, safeTargetDb / 20.0);
        float safePeak = float.IsFinite(maxPeak) ? Math.Clamp(maxPeak, 0.1f, 0.999f) : 0.95f;
        float knee = safePeak * (0.85f / 0.95f);
        float headroom = safePeak - knee;

        for (int pass = 0; pass < 4; pass++)
        {
            double activeRms = ComputeActiveRms(buf);
            if (activeRms < 1e-9)
            {
                return new float[input.Length];
            }

            double gain = targetLinear / activeRms;
            if (pass > 0 && Math.Abs(gain - 1.0) < 0.01)
            {
                break;
            }

            for (int i = 0; i < buf.Length; i++)
            {
                double x = buf[i] * gain;
                double abs = Math.Abs(x);
                if (abs > knee)
                {
                    x = Math.Sign(x) * (knee + headroom * Math.Tanh((abs - knee) / headroom));
                }
                buf[i] = Math.Clamp(x, -safePeak, safePeak);
            }
        }

        float[] output = new float[buf.Length];
        for (int i = 0; i < buf.Length; i++)
        {
            output[i] = Math.Clamp((float)buf[i], -safePeak, safePeak);
        }

        return output;
    }

    public static float[] ApplyCommNetDegradation(
        ReadOnlySpan<float> input,
        CommNetState state,
        int seed,
        double hpHz = 350.0,
        double lpHz = 2550.0)
    {
        switch (state)
        {
            case CommNetState.NoSignal:
                return Array.Empty<float>();

            case CommNetState.PlasmaBlackout:
            {
                const int blackoutLen = SampleRate; // 1.0 s static/ionospheric crackle burst
                float[] noise = GenerateBandLimitedStatic(blackoutLen, -18.0, seed, hpHz, lpHz);
                for (int i = 0; i < blackoutLen; i++)
                {
                    double t = (double)i / SampleRate;
                    double crackle = 0.75 + 0.25 * Math.Sin(2.0 * Math.PI * 17.0 * t) * Math.Sin(2.0 * Math.PI * 23.0 * t);
                    noise[i] = (float)(noise[i] * crackle);
                }
                float[] normalized = NormalizeRmsAndLimit(noise, -18.0, 0.95f);
                ApplyRaisedCosineFades(normalized, fadeInSamples: 2205, fadeOutSamples: 2205); // 50 ms fades
                return normalized;
            }

            case CommNetState.Green:
            {
                if (input.Length == 0)
                {
                    return Array.Empty<float>();
                }

                float[] noise = GenerateBandLimitedStatic(input.Length, -36.0, seed, hpHz, lpHz);
                float[] output = new float[input.Length];
                for (int i = 0; i < input.Length; i++)
                {
                    float s = float.IsFinite(input[i]) ? input[i] : 0f;
                    output[i] = SoftLimitPeak(s + noise[i], 0.95f);
                }
                return output;
            }

            case CommNetState.Orange:
            {
                if (input.Length == 0)
                {
                    return Array.Empty<float>();
                }

                float[] noise = GenerateBandLimitedStatic(input.Length, -20.0, seed, hpHz, lpHz);
                float[] voiceGain = new float[input.Length];
                float[] staticGain = new float[input.Length];
                Array.Fill(voiceGain, 1.0f);
                Array.Fill(staticGain, 1.0f);

                if (input.Length >= 17640) // >= 0.4 s
                {
                    var rng = new XorShift64(seed ^ 0x51A71C);
                    int count = 2 + rng.NextInt(0, 3); // 2..4 micro-dropouts
                    const int margin = 1764; // 40 ms edge safety
                    const int minSpacing = 11025; // 250 ms
                    var centers = new List<int>(count);

                    int attempts = 0;
                    while (centers.Count < count && attempts < 64)
                    {
                        attempts++;
                        int maxCenter = input.Length - margin - 2000;
                        if (maxCenter <= margin + 2000)
                        {
                            break;
                        }
                        int center = rng.NextInt(margin + 2000, maxCenter);
                        bool ok = true;
                        for (int c = 0; c < centers.Count; c++)
                        {
                            if (Math.Abs(centers[c] - center) < minSpacing)
                            {
                                ok = false;
                                break;
                            }
                        }
                        if (ok)
                        {
                            centers.Add(center);
                        }
                    }

                    const int rampLen = 353; // 8 ms Hann ramp
                    foreach (int center in centers)
                    {
                        int dur = rng.NextInt(1543, 3308); // 35..75 ms
                        int start = Math.Max(0, center - dur / 2);
                        int end = Math.Min(input.Length, start + dur);
                        int span = end - start;
                        if (span <= rampLen * 2)
                        {
                            continue;
                        }

                        for (int i = start; i < end; i++)
                        {
                            int rel = i - start;
                            double depth;
                            if (rel < rampLen)
                            {
                                depth = 0.5 * (1.0 - Math.Cos(Math.PI * rel / rampLen));
                            }
                            else if (end - i <= rampLen)
                            {
                                int rem = end - i;
                                depth = 0.5 * (1.0 - Math.Cos(Math.PI * rem / rampLen));
                            }
                            else
                            {
                                depth = 1.0;
                            }

                            float vg = (float)(1.0 - depth * 0.92); // drops to 0.08f
                            float sg = (float)(1.0 + depth * 0.50); // swells 1.5x (+3.5 dB)
                            if (vg < voiceGain[i])
                            {
                                voiceGain[i] = vg;
                            }
                            if (sg > staticGain[i])
                            {
                                staticGain[i] = sg;
                            }
                        }
                    }
                }

                float[] output = new float[input.Length];
                for (int i = 0; i < input.Length; i++)
                {
                    float s = float.IsFinite(input[i]) ? input[i] : 0f;
                    output[i] = SoftLimitPeak(s * voiceGain[i] + noise[i] * staticGain[i], 0.95f);
                }
                return output;
            }

            default:
                return SanitizeCopy(input);
        }
    }

    public static float[] FrameWithQuindar(
        ReadOnlySpan<float> voice,
        CommNetState state,
        double quindarRmsDbfs = -23.0,
        int seed = 1337)
    {
        if (voice.Length == 0 || state is CommNetState.PlasmaBlackout or CommNetState.NoSignal)
        {
            return SanitizeCopy(voice);
        }

        const int toneSamples = 11025; // 250 ms
        const int gapSamples = 1764;   // 40 ms
        const int fadeSamples = 529;   // 12 ms

        float[] intro = GeneratePureTone(2524.0, toneSamples, quindarRmsDbfs, fadeSamples);
        float[] outro = GeneratePureTone(2475.0, toneSamples, quindarRmsDbfs, fadeSamples);

        double floorDbfs = state == CommNetState.Orange ? -20.0 : -36.0;
        float[] preGap = GenerateBandLimitedStatic(gapSamples, floorDbfs, seed ^ 0x111, 350.0, 2550.0);
        float[] postGap = GenerateBandLimitedStatic(gapSamples, floorDbfs, seed ^ 0x222, 350.0, 2550.0);

        float[] output = new float[toneSamples + gapSamples + voice.Length + gapSamples + toneSamples];
        int pos = 0;

        Array.Copy(intro, 0, output, pos, toneSamples);
        pos += toneSamples;

        Array.Copy(preGap, 0, output, pos, gapSamples);
        pos += gapSamples;

        for (int i = 0; i < voice.Length; i++)
        {
            float s = voice[i];
            output[pos + i] = float.IsFinite(s) ? s : 0f;
        }
        pos += voice.Length;

        Array.Copy(postGap, 0, output, pos, gapSamples);
        pos += gapSamples;

        Array.Copy(outro, 0, output, pos, toneSamples);
        return output;
    }

    public static float[] GenerateBandLimitedStatic(
        int length,
        double targetRmsDbfs,
        int seed,
        double hpHz = 350.0,
        double lpHz = 2550.0)
    {
        if (length <= 0)
        {
            return Array.Empty<float>();
        }

        const int warmup = 220;
        var rng = new XorShift64(seed);

        var hpf = new[]
        {
            BiquadSection.CreateHighPass(hpHz, Butterworth6Qs[0], SampleRate),
            BiquadSection.CreateHighPass(hpHz, Butterworth6Qs[1], SampleRate),
            BiquadSection.CreateHighPass(hpHz, Butterworth6Qs[2], SampleRate)
        };
        var lpf = new[]
        {
            BiquadSection.CreateLowPass(lpHz, Butterworth6Qs[0], SampleRate),
            BiquadSection.CreateLowPass(lpHz, Butterworth6Qs[1], SampleRate),
            BiquadSection.CreateLowPass(lpHz, Butterworth6Qs[2], SampleRate)
        };

        double[] raw = new double[length];
        double sumSq = 0.0;
        for (int i = -warmup; i < length; i++)
        {
            double x = rng.NextSignedDouble();
            x = hpf[0].Process(x);
            x = hpf[1].Process(x);
            x = hpf[2].Process(x);
            x = lpf[0].Process(x);
            x = lpf[1].Process(x);
            x = lpf[2].Process(x);

            if (i >= 0)
            {
                raw[i] = x;
                sumSq += x * x;
            }
        }

        double rms = Math.Sqrt(sumSq / length);
        if (rms < 1e-12)
        {
            return new float[length];
        }

        double targetLinear = Math.Pow(10.0, targetRmsDbfs / 20.0);
        double gain = targetLinear / rms;
        float[] output = new float[length];
        for (int i = 0; i < length; i++)
        {
            output[i] = SoftLimitPeak((float)(raw[i] * gain), 0.95f);
        }
        return output;
    }

    internal static float[] GeneratePureTone(double freqHz, int samples, double targetRmsDbfs, int fadeSamples)
    {
        if (samples <= 0)
        {
            return Array.Empty<float>();
        }

        float[] buf = new float[samples];
        double phaseInc = 2.0 * Math.PI * freqHz / SampleRate;
        double phase = 0.0;
        for (int i = 0; i < samples; i++)
        {
            buf[i] = (float)Math.Sin(phase);
            phase += phaseInc;
        }

        ApplyRaisedCosineFades(buf, fadeSamples, fadeSamples);

        double sumSq = 0.0;
        for (int i = 0; i < samples; i++)
        {
            double v = buf[i];
            sumSq += v * v;
        }

        double rms = Math.Sqrt(sumSq / samples);
        if (rms > 1e-12)
        {
            double targetLinear = Math.Pow(10.0, targetRmsDbfs / 20.0);
            float gain = (float)(targetLinear / rms);
            for (int i = 0; i < samples; i++)
            {
                buf[i] = SoftLimitPeak(buf[i] * gain, 0.95f);
            }
        }

        return buf;
    }

    internal static void ApplyRaisedCosineFades(float[] samples, int fadeInSamples, int fadeOutSamples)
    {
        if (samples.Length == 0)
        {
            return;
        }

        int maxHalf = samples.Length / 2;
        int fi = Math.Min(Math.Max(0, fadeInSamples), maxHalf);
        int fo = Math.Min(Math.Max(0, fadeOutSamples), maxHalf);

        for (int i = 0; i < fi; i++)
        {
            double gain = 0.5 * (1.0 - Math.Cos(Math.PI * i / fi));
            samples[i] = (float)(samples[i] * gain);
        }

        for (int i = 0; i < fo; i++)
        {
            double gain = 0.5 * (1.0 - Math.Cos(Math.PI * i / fo));
            samples[samples.Length - 1 - i] = (float)(samples[samples.Length - 1 - i] * gain);
        }
    }

    private static float SoftLimitPeak(float x, float maxPeak)
    {
        float knee = maxPeak * (0.85f / 0.95f);
        float headroom = maxPeak - knee;
        float abs = Math.Abs(x);
        if (abs > knee)
        {
            x = Math.Sign(x) * (knee + headroom * (float)Math.Tanh((abs - knee) / headroom));
        }
        return Math.Clamp(x, -maxPeak, maxPeak);
    }

    private static float[] SanitizeCopy(ReadOnlySpan<float> input)
    {
        float[] copy = new float[input.Length];
        for (int i = 0; i < input.Length; i++)
        {
            float s = input[i];
            copy[i] = float.IsFinite(s) ? s : 0f;
        }
        return copy;
    }

    private static double ComputeActiveRms(double[] samples)
    {
        if (samples.Length == 0)
        {
            return 0.0;
        }

        const int frameLen = 441; // 10 ms
        int numFrames = Math.Max(1, (samples.Length + frameLen - 1) / frameLen);
        double[] frameRms = new double[numFrames];
        double maxFrameRms = 0.0;
        double wholeSumSq = 0.0;

        for (int f = 0; f < numFrames; f++)
        {
            int start = f * frameLen;
            int end = Math.Min(samples.Length, start + frameLen);
            double sumSq = 0.0;
            for (int i = start; i < end; i++)
            {
                double v = samples[i];
                sumSq += v * v;
            }
            wholeSumSq += sumSq;
            double rms = Math.Sqrt(sumSq / (end - start));
            frameRms[f] = rms;
            if (rms > maxFrameRms)
            {
                maxFrameRms = rms;
            }
        }

        if (maxFrameRms <= 1e-12)
        {
            return 0.0;
        }

        double thresh = maxFrameRms * 0.05;
        double activeSumSq = 0.0;
        int activeCount = 0;
        for (int f = 0; f < numFrames; f++)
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
                activeCount += end - start;
            }
        }

        return activeCount > 0
            ? Math.Sqrt(activeSumSq / activeCount)
            : Math.Sqrt(wholeSumSq / samples.Length);
    }

    private static void OverlapAddFrame(
        float[] input,
        int anaPos,
        double[] outAcc,
        double[] winAcc,
        int synPos,
        double[] window)
    {
        int len = Math.Min(window.Length, Math.Min(input.Length - anaPos, outAcc.Length - synPos));
        for (int i = 0; i < len; i++)
        {
            double w = window[i];
            outAcc[synPos + i] += input[anaPos + i] * w;
            winAcc[synPos + i] += w;
        }
    }

    private static double NormalizedCrossCorrelation(float[] buf, int posA, int posB, int len)
    {
        double dot = 0.0;
        double normA = 0.0;
        double normB = 0.0;
        for (int k = 0; k < len; k++)
        {
            double a = buf[posA + k];
            double b = buf[posB + k];
            dot += a * b;
            normA += a * a;
            normB += b * b;
        }
        return dot / (Math.Sqrt(normA * normB) + 1e-24);
    }

    private static float SampleCatmullRom(float[] buf, double pos)
    {
        int n = buf.Length;
        int idx = (int)Math.Floor(pos);
        double t = pos - idx;

        double p0 = buf[Math.Clamp(idx - 1, 0, n - 1)];
        double p1 = buf[Math.Clamp(idx, 0, n - 1)];
        double p2 = buf[Math.Clamp(idx + 1, 0, n - 1)];
        double p3 = buf[Math.Clamp(idx + 2, 0, n - 1)];

        double t2 = t * t;
        double t3 = t2 * t;
        double val = 0.5 * (
            (2.0 * p1) +
            (-p0 + p2) * t +
            (2.0 * p0 - 5.0 * p1 + 4.0 * p2 - p3) * t2 +
            (-p0 + 3.0 * p1 - 3.0 * p2 + p3) * t3);

        return (float)val;
    }

    internal struct BiquadSection
    {
        private readonly double _b0, _b1, _b2, _a1, _a2;
        private double _z1, _z2;

        private BiquadSection(double b0, double b1, double b2, double a1, double a2)
        {
            _b0 = b0;
            _b1 = b1;
            _b2 = b2;
            _a1 = a1;
            _a2 = a2;
            _z1 = 0.0;
            _z2 = 0.0;
        }

        public static BiquadSection CreateLowPass(double freqHz, double q, double sampleRate)
        {
            double w0 = 2.0 * Math.PI * freqHz / sampleRate;
            double cosw = Math.Cos(w0);
            double alpha = Math.Sin(w0) / (2.0 * q);
            double a0 = 1.0 + alpha;
            double b1 = 1.0 - cosw;
            double b0 = b1 * 0.5;
            return new BiquadSection(
                b0 / a0,
                b1 / a0,
                b0 / a0,
                (-2.0 * cosw) / a0,
                (1.0 - alpha) / a0);
        }

        public static BiquadSection CreateHighPass(double freqHz, double q, double sampleRate)
        {
            double w0 = 2.0 * Math.PI * freqHz / sampleRate;
            double cosw = Math.Cos(w0);
            double alpha = Math.Sin(w0) / (2.0 * q);
            double a0 = 1.0 + alpha;
            double onePlusCos = 1.0 + cosw;
            double b0 = onePlusCos * 0.5;
            return new BiquadSection(
                b0 / a0,
                (-onePlusCos) / a0,
                b0 / a0,
                (-2.0 * cosw) / a0,
                (1.0 - alpha) / a0);
        }

        public double Process(double x)
        {
            double y = _b0 * x + _z1;
            _z1 = _b1 * x - _a1 * y + _z2;
            _z2 = _b2 * x - _a2 * y;
            return y;
        }
    }

    internal struct XorShift64
    {
        private ulong _state;

        public XorShift64(int seed)
        {
            ulong s = (ulong)(uint)seed;
            _state = s == 0 ? 0x9E3779B97F4A7C15UL : (s ^ 0x9E3779B97F4A7C15UL);
            // Mix a few rounds so small seeds diverge immediately
            for (int i = 0; i < 4; i++)
            {
                NextUInt64();
            }
        }

        public ulong NextUInt64()
        {
            ulong x = _state;
            x ^= x >> 12;
            x ^= x << 25;
            x ^= x >> 27;
            _state = x;
            return x * 0x2545F4914F6CDD1DUL;
        }

        public double NextDouble()
        {
            return (NextUInt64() >> 11) * (1.0 / (1UL << 53));
        }

        public double NextSignedDouble()
        {
            return NextDouble() * 2.0 - 1.0;
        }

        public int NextInt(int minInclusive, int maxExclusive)
        {
            if (maxExclusive <= minInclusive)
            {
                return minInclusive;
            }
            ulong span = (ulong)(maxExclusive - minInclusive);
            return minInclusive + (int)(NextUInt64() % span);
        }
    }
}
