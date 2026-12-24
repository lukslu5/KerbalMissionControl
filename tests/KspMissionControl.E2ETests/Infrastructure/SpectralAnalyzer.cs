using System.Buffers.Binary;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Xunit.Sdk;

namespace KspMissionControl.E2ETests.Infrastructure;

public sealed record AudioMetadata(
    string CodecName,
    int SampleRate,
    int Channels,
    double DurationSec,
    long FileSizeBytes,
    long BitRate);

public sealed record QuindarToneResult(
    bool Detected,
    double PeakHz,
    double ConcentrationRatio,
    double DurationSec,
    double RmsDbfs,
    double GapBeforeSpeechMs);

public sealed record SpectralReport
{
    public double DurationSec { get; init; }
    public int SampleCount { get; init; }
    public int SampleRate { get; init; } = 44100;
    public double PeakLinear { get; init; }
    public double PeakDbfs { get; init; } = -120.0;
    public int ClippedSampleRuns { get; init; }
    public double OverallRmsDbfs { get; init; } = -120.0;
    public double ActiveRmsDbfs { get; init; } = -120.0;
    public double NoiseFloorDbfs { get; init; } = -120.0;
    public double ActiveDutyCycle { get; init; }

    public double BandEnergyLt300 { get; init; }
    public double BandEnergy300To1k { get; init; }
    public double BandEnergy1kTo3k { get; init; }
    public double BandEnergy300To3000 { get; init; }
    public double BandEnergy3kTo5k { get; init; }
    public double BandEnergyGt3500 { get; init; }
    public double BandEnergyGt5k { get; init; }

    public double PassbandMeanDb300To3000 { get; init; }
    public double StopbandMeanDbGt3500 { get; init; }
    public double HighFreqRolloffDb { get; init; }

    public double SpectralCentroidHz { get; init; }
    public double PeakFrequencyHz { get; init; }
    public double SpectralFlatness { get; init; }
    public double Top3TonalConcentrationRatio { get; init; }

    public QuindarToneResult IntroQuindar { get; init; } = new(false, 0, 0, 0, -120, 0);
    public QuindarToneResult OutroQuindar { get; init; } = new(false, 0, 0, 0, -120, 0);

    public double EstimatedF0Hz { get; init; }
    public double VoicedFrameRatio { get; init; }
    public int MicroDropoutCount { get; init; }
    public double ReversalAsymmetryRatio { get; init; } = 1.0;
}

public static class SpectralAnalyzer
{
    public const int TargetSampleRate = 44100;

    public static async Task<string> GetFfprobeVersionAsync()
    {
        var ffprobe = TestEnvironment.RequireFfprobe();
        var (code, stdout, stderr) = await RunProcessTextAsync(ffprobe, ["-version"]);
        if (code != 0)
            throw new XunitException($"ffprobe -version failed (exit {code}): {stderr}");
        return stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "unknown";
    }

    public static async Task<AudioMetadata> ProbeAsync(string audioPath)
    {
        if (!File.Exists(audioPath))
            throw new XunitException($"Audio file not found: '{audioPath}'.");

        var ffprobe = TestEnvironment.RequireFfprobe();
        var (code, stdout, stderr) = await RunProcessTextAsync(
            ffprobe,
            ["-v", "quiet", "-print_format", "json", "-show_format", "-show_streams", audioPath]);

        if (code != 0 || string.IsNullOrWhiteSpace(stdout))
            throw new XunitException($"ffprobe failed on '{audioPath}' (exit {code}): {stderr}");

        using var doc = JsonDocument.Parse(stdout);
        var root = doc.RootElement;
        if (!root.TryGetProperty("streams", out var streams) || streams.GetArrayLength() == 0)
            throw new XunitException($"No streams found by ffprobe in '{audioPath}'.");

        JsonElement? audioStream = null;
        foreach (var s in streams.EnumerateArray())
        {
            if (s.TryGetProperty("codec_type", out var ct) && ct.GetString() == "audio")
            {
                audioStream = s;
                break;
            }
        }
        if (audioStream is null)
            throw new XunitException($"No audio stream found in '{audioPath}'.");

        var stream = audioStream.Value;
        var codec = stream.TryGetProperty("codec_name", out var cn) ? cn.GetString() ?? "" : "";
        var srStr = stream.TryGetProperty("sample_rate", out var srProp) ? srProp.GetString() ?? "0" : "0";
        var ch = stream.TryGetProperty("channels", out var chProp) ? chProp.GetInt32() : 0;

        double dur = 0;
        if (stream.TryGetProperty("duration", out var sdProp) && double.TryParse(sdProp.GetString(), System.Globalization.CultureInfo.InvariantCulture, out var sd))
            dur = sd;

        long size = new FileInfo(audioPath).Length;
        long bitRate = 0;
        if (root.TryGetProperty("format", out var fmt))
        {
            if (dur <= 0 && fmt.TryGetProperty("duration", out var fdProp) && double.TryParse(fdProp.GetString(), System.Globalization.CultureInfo.InvariantCulture, out var fd))
                dur = fd;
            if (fmt.TryGetProperty("bit_rate", out var brProp))
                long.TryParse(brProp.GetString(), out bitRate);
        }

        return new AudioMetadata(
            codec,
            int.TryParse(srStr, out var sr) ? sr : 0,
            ch,
            dur,
            size,
            bitRate);
    }

    public static async Task<float[]> DecodeMono44100Async(string audioPath)
    {
        if (!File.Exists(audioPath))
            throw new XunitException($"Audio file does not exist: '{audioPath}'.");

        var fi = new FileInfo(audioPath);
        if (fi.Length == 0)
            throw new XunitException($"Audio file is empty (0 bytes): '{audioPath}'.");

        if (Path.GetExtension(audioPath).Equals(".wav", StringComparison.OrdinalIgnoreCase))
        {
            if (TryReadRiffWavMono44100(audioPath, out var directSamples))
            {
                if (directSamples.Length == 0)
                    throw new XunitException($"WAV file '{audioPath}' has 0 audio frames.");
                return directSamples;
            }
        }

        var ffmpeg = TestEnvironment.RequireFfmpeg();
        var psi = new ProcessStartInfo
        {
            FileName = ffmpeg,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("-v");
        psi.ArgumentList.Add("error");
        psi.ArgumentList.Add("-i");
        psi.ArgumentList.Add(audioPath);
        psi.ArgumentList.Add("-f");
        psi.ArgumentList.Add("f32le");
        psi.ArgumentList.Add("-acodec");
        psi.ArgumentList.Add("pcm_f32le");
        psi.ArgumentList.Add("-ac");
        psi.ArgumentList.Add("1");
        psi.ArgumentList.Add("-ar");
        psi.ArgumentList.Add(TargetSampleRate.ToString());
        psi.ArgumentList.Add("pipe:1");

        using var proc = new Process { StartInfo = psi };
        if (!proc.Start())
            throw new XunitException($"Failed to start ffmpeg at '{ffmpeg}'.");

        using var ms = new MemoryStream();
        var copyTask = proc.StandardOutput.BaseStream.CopyToAsync(ms);
        var errTask = proc.StandardError.ReadToEndAsync();

        await Task.WhenAll(copyTask, errTask);
        await proc.WaitForExitAsync();

        if (proc.ExitCode != 0)
            throw new XunitException($"ffmpeg failed decoding '{audioPath}' (exit {proc.ExitCode}): {errTask.Result}");

        var bytes = ms.ToArray();
        if (bytes.Length < 4 || bytes.Length % 4 != 0)
            throw new XunitException($"ffmpeg returned invalid f32le byte length ({bytes.Length}) for '{audioPath}'.");

        var result = ConvertF32LeBytesToFloatArray(bytes);
        return result;
    }

    private static float[] ConvertF32LeBytesToFloatArray(byte[] bytes)
    {
        var floatSpan = MemoryMarshal.Cast<byte, float>(bytes.AsSpan());
        var result = floatSpan.ToArray();
        foreach (var s in result)
        {
            if (float.IsNaN(s) || float.IsInfinity(s))
                throw new XunitException("Decoded audio contains NaN or Infinity samples.");
        }
        return result;
    }

    public static async Task<SpectralReport> AnalyzeFileAsync(string audioPath)
    {
        var samples = await DecodeMono44100Async(audioPath);
        return Analyze(samples, TargetSampleRate);
    }

    public static SpectralReport Analyze(float[] samples, int sampleRate = TargetSampleRate)
    {
        if (samples.Length == 0)
            throw new XunitException("Cannot analyze empty sample buffer.");

        foreach (var s in samples)
        {
            if (float.IsNaN(s) || float.IsInfinity(s))
                throw new XunitException("Sample buffer contains NaN or Infinity.");
        }

        double durationSec = (double)samples.Length / sampleRate;

        // Peak, Clipped runs, Overall RMS
        double peakLinear = 0;
        double sumSq = 0;
        int clippedRuns = 0;
        int currentClipRun = 0;
        for (int i = 0; i < samples.Length; i++)
        {
            double abs = Math.Abs(samples[i]);
            if (abs > peakLinear) peakLinear = abs;
            sumSq += (double)samples[i] * samples[i];

            if (abs >= 0.9999)
            {
                currentClipRun++;
            }
            else
            {
                if (currentClipRun >= 3) clippedRuns++;
                currentClipRun = 0;
            }
        }
        if (currentClipRun >= 3) clippedRuns++;

        double peakDbfs = LinearToDbfs(peakLinear);
        double overallRmsDbfs = LinearToDbfs(Math.Sqrt(sumSq / samples.Length));

        // 20 ms frames (hop 10 ms) for active RMS, noise floor, duty cycle
        int frameLen20Ms = Math.Max(1, sampleRate / 50); // 882 samples
        int hop10Ms = Math.Max(1, sampleRate / 100);     // 441 samples
        var frameRmsDb = ComputeFrameRmsDb(samples, frameLen20Ms, hop10Ms);

        var activeFrames = frameRmsDb.Where(db => db > -45.0).ToArray();
        double activeRmsDbfs;
        if (activeFrames.Length > 0)
        {
            double meanPower = activeFrames.Average(db => Math.Pow(10.0, db / 10.0));
            activeRmsDbfs = 10.0 * Math.Log10(Math.Max(meanPower, 1e-12));
        }
        else
        {
            activeRmsDbfs = overallRmsDbfs;
        }

        var nonSilentFrames = frameRmsDb.Where(db => db > -90.0).OrderBy(db => db).ToArray();
        double noiseFloorDbfs = nonSilentFrames.Length > 0
            ? PercentileSorted(nonSilentFrames, 0.10)
            : -120.0;

        double activeThreshold = Math.Max(-45.0, activeRmsDbfs - 14.0);
        double activeDutyCycle = frameRmsDb.Length > 0
            ? (double)frameRmsDb.Count(db => db >= activeThreshold) / frameRmsDb.Length
            : 0.0;

        // 4096-pt Hann FFT averaged power spectrum
        const int fftSize = 4096;
        const int hopSize = 2048;
        var avgPower = ComputeAveragePowerSpectrum(samples, fftSize, hopSize);
        double binHz = (double)sampleRate / fftSize;

        double totalBandEnergy = SumBandEnergy(avgPower, binHz, 20.0, 20000.0);
        double denom = Math.Max(totalBandEnergy, 1e-18);

        double eLt300 = SumBandEnergy(avgPower, binHz, 20.0, 300.0) / denom;
        double e300To1k = SumBandEnergy(avgPower, binHz, 300.0, 1000.0) / denom;
        double e1kTo3k = SumBandEnergy(avgPower, binHz, 1000.0, 3000.0) / denom;
        double e300To3k = SumBandEnergy(avgPower, binHz, 300.0, 3000.0) / denom;
        double e3kTo5k = SumBandEnergy(avgPower, binHz, 3000.0, 5000.0) / denom;
        double eGt3500 = SumBandEnergy(avgPower, binHz, 3500.0, 20000.0) / denom;
        double eGt5k = SumBandEnergy(avgPower, binHz, 5000.0, 20000.0) / denom;

        double passMeanDb = MeanBandDb(avgPower, binHz, 300.0, 3000.0);
        double stopMeanDb = MeanBandDb(avgPower, binHz, 3500.0, 16000.0);
        double rolloffDb = passMeanDb - stopMeanDb;

        // Spectral centroid, peak freq, flatness (300-3000 Hz), top-3 tonal concentration
        double weightedFreqSum = 0;
        double peakPower = -1;
        double peakFreqHz = 0;
        int maxBin = Math.Min(avgPower.Length - 1, (int)Math.Floor(20000.0 / binHz));
        int minBin = Math.Max(1, (int)Math.Ceiling(20.0 / binHz));

        var passbandPowers = new List<double>();
        var allTonalBins = new List<double>();
        for (int b = minBin; b <= maxBin; b++)
        {
            double f = b * binHz;
            double p = avgPower[b];
            weightedFreqSum += f * p;
            allTonalBins.Add(p);
            if (p > peakPower)
            {
                peakPower = p;
                peakFreqHz = f;
            }
            if (f >= 300.0 && f <= 3000.0)
                passbandPowers.Add(Math.Max(p, 1e-18));
        }
        double centroidHz = weightedFreqSum / denom;

        double flatness = 0;
        if (passbandPowers.Count > 0)
        {
            double logMean = passbandPowers.Average(p => Math.Log(p));
            double arithMean = passbandPowers.Average();
            flatness = arithMean > 1e-18 ? Math.Exp(logMean) / arithMean : 0.0;
        }

        double top3Ratio = allTonalBins.OrderByDescending(x => x).Take(3).Sum() / denom;

        // Quindar intro & outro detection (8192-pt FFT on edges)
        var introQuindar = DetectQuindarEdge(samples, sampleRate, isIntro: true, noiseFloorDbfs, activeRmsDbfs);
        var outroQuindar = DetectQuindarEdge(samples, sampleRate, isIntro: false, noiseFloorDbfs, activeRmsDbfs);

        // YIN F0 & Voiced ratio
        var (f0Hz, voicedRatio) = EstimateYinF0(samples, sampleRate);

        // Micro-dropouts inside active speech body (excluding Quindar margins)
        int microDropouts = CountMicroDropouts(frameRmsDb, durationSec);

        // Reversal asymmetry
        double reversalRatio = ComputeReversalAsymmetry(samples, sampleRate, activeRmsDbfs, durationSec);

        return new SpectralReport
        {
            DurationSec = durationSec,
            SampleCount = samples.Length,
            SampleRate = sampleRate,
            PeakLinear = peakLinear,
            PeakDbfs = peakDbfs,
            ClippedSampleRuns = clippedRuns,
            OverallRmsDbfs = overallRmsDbfs,
            ActiveRmsDbfs = activeRmsDbfs,
            NoiseFloorDbfs = noiseFloorDbfs,
            ActiveDutyCycle = activeDutyCycle,
            BandEnergyLt300 = eLt300,
            BandEnergy300To1k = e300To1k,
            BandEnergy1kTo3k = e1kTo3k,
            BandEnergy300To3000 = e300To3k,
            BandEnergy3kTo5k = e3kTo5k,
            BandEnergyGt3500 = eGt3500,
            BandEnergyGt5k = eGt5k,
            PassbandMeanDb300To3000 = passMeanDb,
            StopbandMeanDbGt3500 = stopMeanDb,
            HighFreqRolloffDb = rolloffDb,
            SpectralCentroidHz = centroidHz,
            PeakFrequencyHz = peakFreqHz,
            SpectralFlatness = flatness,
            Top3TonalConcentrationRatio = top3Ratio,
            IntroQuindar = introQuindar,
            OutroQuindar = outroQuindar,
            EstimatedF0Hz = f0Hz,
            VoicedFrameRatio = voicedRatio,
            MicroDropoutCount = microDropouts,
            ReversalAsymmetryRatio = reversalRatio
        };
    }

    public static double CrossCorrelationMax(float[] a, float[] b)
    {
        int len = Math.Min(a.Length, b.Length);
        if (len == 0) return 0;

        double normA = 0, normB = 0;
        for (int i = 0; i < len; i++)
        {
            normA += (double)a[i] * a[i];
            normB += (double)b[i] * b[i];
        }
        double denom = Math.Sqrt(normA * normB);
        if (denom < 1e-12) return 0;

        // Check normalized dot product across small shifts
        double best = 0;
        int maxLag = Math.Min(len / 4, 2205);
        for (int lag = -maxLag; lag <= maxLag; lag += 44)
        {
            double dot = 0;
            for (int i = 0; i < len; i++)
            {
                int j = i + lag;
                if (j >= 0 && j < len)
                    dot += (double)a[i] * b[j];
            }
            double corr = Math.Abs(dot) / denom;
            if (corr > best) best = corr;
        }
        return best;
    }

    public static void WriteWavPcm16(string path, float[] samples, int sampleRate = TargetSampleRate)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        using var bw = new BinaryWriter(fs);

        int dataBytes = samples.Length * 2;
        bw.Write("RIFF"u8);
        bw.Write(36 + dataBytes);
        bw.Write("WAVE"u8);
        bw.Write("fmt "u8);
        bw.Write(16); // PCM fmt chunk size
        bw.Write((short)1); // PCM
        bw.Write((short)1); // Mono
        bw.Write(sampleRate);
        bw.Write(sampleRate * 2);
        bw.Write((short)2);
        bw.Write((short)16);
        bw.Write("data"u8);
        bw.Write(dataBytes);

        for (int i = 0; i < samples.Length; i++)
        {
            float clamped = Math.Clamp(samples[i], -1.0f, 1.0f);
            short pcm = (short)Math.Round(clamped * short.MaxValue);
            bw.Write(pcm);
        }
    }

    private static QuindarToneResult DetectQuindarEdge(
        float[] samples,
        int sampleRate,
        bool isIntro,
        double noiseFloorDbfs,
        double activeRmsDbfs)
    {
        // Trim near-silence (-60 dBFS) from outer edges
        const double silenceThresh = 0.001; // -60 dBFS
        int firstNonSilent = 0;
        while (firstNonSilent < samples.Length && Math.Abs(samples[firstNonSilent]) < silenceThresh)
            firstNonSilent++;

        int lastNonSilent = samples.Length - 1;
        while (lastNonSilent > firstNonSilent && Math.Abs(samples[lastNonSilent]) < silenceThresh)
            lastNonSilent--;

        if (lastNonSilent - firstNonSilent < sampleRate / 20)
            return new QuindarToneResult(false, 0, 0, 0, -120, 0);

        int nonSilentSpan = lastNonSilent - firstNonSilent + 1;
        int searchSamples = Math.Min((int)(0.50 * sampleRate), nonSilentSpan / 2);
        int regionStart = isIntro ? firstNonSilent : lastNonSilent - searchSamples + 1;
        int regionEnd = regionStart + searchSamples;

        // Scan 25 ms blocks (12.5 ms hop) with 4096-pt zero-padded FFT (~10.8 Hz bin spacing)
        // to enforce steady-state narrowband 2400-2600 Hz continuity without gap bridging.
        int blockLen = Math.Max(64, (int)(0.025 * sampleRate)); // ~1102 samples
        int hopLen = Math.Max(32, blockLen / 2);                // ~551 samples (12.5 ms)
        const int blockFft = 4096;
        double blockBinHz = (double)sampleRate / blockFft;
        int minBlockQBin = (int)Math.Floor(2350.0 / blockBinHz);
        int maxBlockQBin = (int)Math.Ceiling(2650.0 / blockBinHz);

        var candidates = new List<(int Pos, double PeakHz, double RmsDb)>();
        for (int pos = regionStart; pos + blockLen <= regionEnd; pos += hopLen)
        {
            var block = new float[blockLen];
            Array.Copy(samples, pos, block, 0, blockLen);
            var pwr = ComputeAveragePowerSpectrum(block, blockFft, blockLen);
            double total = SumBandEnergy(pwr, blockBinHz, 200.0, 5000.0);
            double quindarBand = SumBandEnergy(pwr, blockBinHz, 2400.0, 2600.0);
            double rmsDb = LinearToDbfs(ComputeRmsLinear(block));
            if (total <= 1e-12 || quindarBand / total < 0.70 || rmsDb <= -40.0)
                continue;

            double bestBlockP = -1;
            double blockPeakHz = 0;
            for (int b = minBlockQBin; b <= Math.Min(pwr.Length - 1, maxBlockQBin); b++)
            {
                if (pwr[b] > bestBlockP)
                {
                    bestBlockP = pwr[b];
                    blockPeakHz = b * blockBinHz;
                }
            }

            if (blockPeakHz is >= 2400.0 and <= 2600.0)
                candidates.Add((pos, blockPeakHz, rmsDb));
        }

        if (candidates.Count < 8)
            return new QuindarToneResult(false, 0, 0, 0, -120, 0);

        // Take strictly contiguous, frequency-stable (<= 25 Hz step) cluster nearest the edge
        int toneStart;
        int toneEnd;
        if (isIntro)
        {
            toneStart = candidates[0].Pos;
            toneEnd = toneStart + blockLen;
            double prevPeak = candidates[0].PeakHz;
            for (int i = 1; i < candidates.Count; i++)
            {
                if (candidates[i].Pos <= toneEnd && Math.Abs(candidates[i].PeakHz - prevPeak) <= 25.0)
                {
                    toneEnd = candidates[i].Pos + blockLen;
                    prevPeak = candidates[i].PeakHz;
                }
                else
                {
                    break;
                }
            }
        }
        else
        {
            toneEnd = candidates[^1].Pos + blockLen;
            toneStart = candidates[^1].Pos;
            double prevPeak = candidates[^1].PeakHz;
            for (int i = candidates.Count - 2; i >= 0; i--)
            {
                if (candidates[i].Pos + blockLen >= toneStart && Math.Abs(candidates[i].PeakHz - prevPeak) <= 25.0)
                {
                    toneStart = candidates[i].Pos;
                    prevPeak = candidates[i].PeakHz;
                }
                else
                {
                    break;
                }
            }
        }

        int sliceLen = toneEnd - toneStart;
        if (sliceLen < (int)(0.135 * sampleRate))
            return new QuindarToneResult(false, 0, 0, 0, -120, 0);

        // Measure steady-state -6 dB active width in 5 ms sub-frames to eliminate block-edge overshoot
        // and reject 55-130 ms probe pulses.
        int subWin = Math.Max(1, sampleRate / 200); // 5 ms (~220 samples)
        int subCount = sliceLen / subWin;
        if (subCount > 0)
        {
            var subRms = new double[subCount];
            double maxSubRms = 0;
            for (int s = 0; s < subCount; s++)
            {
                double r = ComputeRmsLinear(samples.AsSpan(toneStart + s * subWin, subWin));
                subRms[s] = r;
                if (r > maxSubRms) maxSubRms = r;
            }
            double halfThresh = maxSubRms * 0.5; // -6 dB
            int activeSubCount = subRms.Count(r => r >= halfThresh);
            double activeDurSec = (double)(activeSubCount * subWin) / sampleRate;
            if (activeDurSec < 0.135)
                return new QuindarToneResult(false, 0, 0, 0, -120, 0);
        }

        var slice = new float[sliceLen];
        Array.Copy(samples, toneStart, slice, 0, sliceLen);

        // 8192-pt zero-padded Hann FFT -> 5.38 Hz resolution
        const int edgeFft = 8192;
        var spec = ComputeAveragePowerSpectrum(slice, edgeFft, Math.Max(sliceLen, edgeFft));
        double binHz = (double)sampleRate / edgeFft;

        int minQBin = (int)Math.Floor(2200.0 / binHz);
        int maxQBin = Math.Min(spec.Length - 1, (int)Math.Ceiling(2800.0 / binHz));
        double bestP = -1;
        double peakHz = 0;
        for (int b = minQBin; b <= maxQBin; b++)
        {
            if (spec[b] > bestP)
            {
                bestP = spec[b];
                peakHz = b * binHz;
            }
        }

        double totalAudioE = SumBandEnergy(spec, binHz, 200.0, 5000.0);
        double narrowE = SumBandEnergy(spec, binHz, peakHz - 60.0, peakHz + 60.0);
        double concRatio = totalAudioE > 1e-18 ? narrowE / totalAudioE : 0.0;
        double toneDurSec = (double)sliceLen / sampleRate;
        double toneRmsDb = LinearToDbfs(ComputeRmsLinear(slice));

        // Measure gap using 10 ms frame RMS relative to noise floor & active speech RMS
        // so -36 dBFS radio static between Quindar and speech is accurately measured as gap.
        double speechGateDb = Math.Min(
            activeRmsDbfs - 6.0,
            Math.Max(noiseFloorDbfs + 8.0, activeRmsDbfs - 18.0));
        int gapFrameLen = Math.Max(1, sampleRate / 100); // 10 ms
        int gapHop = Math.Max(1, gapFrameLen / 2);       // 5 ms
        double gapMs = 0;
        if (isIntro)
        {
            int pos = toneEnd;
            while (pos + gapFrameLen <= samples.Length)
            {
                double frameDb = LinearToDbfs(ComputeRmsLinear(samples.AsSpan(pos, gapFrameLen)));
                if (frameDb >= speechGateDb)
                    break;
                pos += gapHop;
            }
            gapMs = Math.Max(0.0, (pos - toneEnd) * 1000.0 / sampleRate);
        }
        else
        {
            int pos = toneStart - gapFrameLen;
            while (pos >= 0)
            {
                double frameDb = LinearToDbfs(ComputeRmsLinear(samples.AsSpan(pos, gapFrameLen)));
                if (frameDb >= speechGateDb)
                    break;
                pos -= gapHop;
            }
            int speechEnd = Math.Min(toneStart, pos + gapFrameLen);
            gapMs = Math.Max(0.0, (toneStart - speechEnd) * 1000.0 / sampleRate);
        }

        bool detected = concRatio >= 0.75 && peakHz is >= 2400.0 and <= 2600.0;
        return new QuindarToneResult(detected, peakHz, concRatio, toneDurSec, toneRmsDb, gapMs);
    }

    private static (double MedianF0Hz, double VoicedRatio) EstimateYinF0(float[] samples, int sampleRate)
    {
        int frameSize = 2048;
        int hop = 512;
        int minLag = Math.Max(2, sampleRate / 420); // ~105
        int maxLag = Math.Min(frameSize / 2 - 1, sampleRate / 80); // ~551
        if (samples.Length < frameSize)
            return (0, 0);

        var f0Values = new List<double>();
        int activeFrames = 0;
        var diff = new double[maxLag + 1];
        var cmndf = new double[maxLag + 1];

        for (int start = 0; start + frameSize <= samples.Length; start += hop)
        {
            double rmsSq = 0;
            for (int i = 0; i < frameSize; i++)
            {
                double v = samples[start + i];
                rmsSq += v * v;
            }
            double db = LinearToDbfs(Math.Sqrt(rmsSq / frameSize));
            if (db < -40.0)
                continue;

            activeFrames++;
            Array.Clear(diff);
            int half = frameSize / 2;
            for (int tau = 1; tau <= maxLag; tau++)
            {
                double sum = 0;
                for (int j = 0; j < half; j++)
                {
                    double d = samples[start + j] - samples[start + j + tau];
                    sum += d * d;
                }
                diff[tau] = sum;
            }

            cmndf[0] = 1.0;
            double runningSum = 0;
            for (int tau = 1; tau <= maxLag; tau++)
            {
                runningSum += diff[tau];
                cmndf[tau] = runningSum > 1e-12 ? diff[tau] * tau / runningSum : 1.0;
            }

            int bestTau = -1;
            double bestVal = 1.0;
            for (int tau = minLag; tau <= maxLag; tau++)
            {
                if (cmndf[tau] < 0.20)
                {
                    while (tau + 1 <= maxLag && cmndf[tau + 1] < cmndf[tau])
                        tau++;
                    bestTau = tau;
                    bestVal = cmndf[tau];
                    break;
                }
            }

            if (bestTau > 0 && bestVal < 0.20)
            {
                // Reject high-frequency pure/narrowband tones (e.g. 900-4000 Hz probe pings / SSTV / Quindar)
                // whose true period < minLag has a deep CMNDF minimum (< 0.22 and <= bestVal + 0.05)
                // and would otherwise alias via integer multiples into [minLag, maxLag].
                int hfMinLag = Math.Max(4, sampleRate / 4000);
                int hfMaxLag = Math.Min(minLag - 1, sampleRate / 900);
                double minHfCmndf = 1.0;
                for (int tau = hfMinLag; tau <= hfMaxLag; tau++)
                {
                    if (cmndf[tau] < minHfCmndf)
                        minHfCmndf = cmndf[tau];
                }

                if (minHfCmndf < 0.22 && minHfCmndf <= bestVal + 0.05)
                    continue;

                // For FSK / frequency-hopping signals (e.g. 40 ms SSTV symbols) that straddle transitions
                // inside the 2048-sample (46.4 ms) frame, full-frame minHfCmndf spikes across the boundary
                // while stationary 512-sample (11.6 ms) sub-windows retain a deep HF CMNDF minimum
                // (< 0.12 and <= bestVal + 0.05).
                if (hfMaxLag >= hfMinLag)
                {
                    const int subWinSize = 512;
                    const int subHalf = subWinSize / 2;
                    double minSubHfCmndf = 1.0;
                    for (int subStart = start; subStart + subHalf + hfMaxLag <= start + frameSize; subStart += subWinSize)
                    {
                        double subRunningSum = 0;
                        for (int tau = 1; tau <= hfMaxLag; tau++)
                        {
                            double sum = 0;
                            for (int j = 0; j < subHalf; j++)
                            {
                                double d = samples[subStart + j] - samples[subStart + j + tau];
                                sum += d * d;
                            }
                            subRunningSum += sum;
                            if (tau >= hfMinLag)
                            {
                                double c = subRunningSum > 1e-12 ? sum * tau / subRunningSum : 1.0;
                                if (c < minSubHfCmndf)
                                    minSubHfCmndf = c;
                            }
                        }
                    }

                    if (minSubHfCmndf < 0.12 && minSubHfCmndf <= bestVal + 0.05)
                        continue;
                }

                // Recover true F0 when the 350 Hz 6th-order HPF attenuates F0 (and 2*F0 for low male voices)
                // enough for 2*F0 or 3*F0 to cross CMNDF < 0.20 first. Require both relative (<= 0.80x)
                // and absolute (>= 0.010) CMNDF improvement so clean fractional-lag frames never octave-halve.
                int origTau = bestTau;
                for (int mult = 2; mult <= 3; mult++)
                {
                    int center = mult * origTau;
                    if (center > maxLag)
                        break;

                    int radius = Math.Max(4, center / 16);
                    int lo = Math.Max(minLag, center - radius);
                    int hi = Math.Min(maxLag, center + radius);
                    int candTau = lo;
                    double candVal = cmndf[lo];
                    for (int t = lo + 1; t <= hi; t++)
                    {
                        if (cmndf[t] < candVal)
                        {
                            candVal = cmndf[t];
                            candTau = t;
                        }
                    }

                    if (candVal < 0.20 && candVal <= bestVal * 0.80 && (bestVal - candVal) >= 0.010)
                    {
                        bestTau = candTau;
                        bestVal = candVal;
                    }
                }

                f0Values.Add((double)sampleRate / bestTau);
            }
        }

        if (activeFrames == 0 || f0Values.Count == 0)
            return (0, 0);

        f0Values.Sort();
        double median = f0Values[f0Values.Count / 2];
        double voicedRatio = (double)f0Values.Count / activeFrames;
        return (median, voicedRatio);
    }

    private static int CountMicroDropouts(double[] frameRmsDb, double durationSec)
    {
        if (frameRmsDb.Length < 20)
            return 0;

        int skipFrames = durationSec > 0.9 ? 35 : 0; // skip 0.35s Quindar + pre/post gap margins
        int startIdx = skipFrames;
        int endIdx = frameRmsDb.Length - skipFrames;
        if (endIdx - startIdx < 15)
            return 0;

        int count = 0;
        int dipRun = 0;
        for (int i = startIdx; i < endIdx; i++)
        {
            int winStart = Math.Max(startIdx, i - 25);
            int winEnd = Math.Min(endIdx, i + 25);
            var local = frameRmsDb[winStart..winEnd].OrderBy(x => x).ToArray();
            double localMedian = local[local.Length / 2];

            bool isSpeechRegion = localMedian >= -30.0;
            // Require true carrier/signal drop below -44 dBFS so natural -36 dBFS Green inter-word pauses are not flagged.
            bool isDip = isSpeechRegion && frameRmsDb[i] <= -44.0 && frameRmsDb[i] <= localMedian - 14.0;
            if (isDip)
            {
                dipRun++;
            }
            else
            {
                if (dipRun is >= 2 and <= 15)
                    count++;
                dipRun = 0;
            }
        }
        if (dipRun is >= 2 and <= 15)
            count++;

        return count;
    }

    private static double ComputeReversalAsymmetry(float[] samples, int sampleRate, double activeRmsDbfs, double durationSec)
    {
        int win = Math.Max(1, sampleRate / 50); // 20 ms
        int hop = Math.Max(1, sampleRate / 100); // 10 ms
        var env = ComputeFrameRmsDb(samples, win, hop);
        if (env.Length < 16)
            return 1.0;

        int skip = durationSec > 1.2 ? 38 : 0;
        int start = skip;
        int end = env.Length - skip;
        if (end - start < 10)
            return 1.0;

        double peakFloor = Math.Max(-34.0, activeRmsDbfs - 14.0);
        var peaks = new List<int>();
        for (int i = start + 2; i < end - 2; i++)
        {
            if (env[i] >= peakFloor &&
                env[i] >= env[i - 1] && env[i] >= env[i + 1] &&
                env[i] >= env[i - 2] && env[i] >= env[i + 2])
            {
                if (peaks.Count == 0 || i - peaks[^1] >= 8) // >= 80 ms spacing
                    peaks.Add(i);
            }
        }

        if (peaks.Count < 2)
            return 1.0;

        var ratios = new List<double>();
        foreach (var p in peaks)
        {
            double dropTarget = env[p] - 10.0;
            int left = p;
            while (left > start && env[left] > dropTarget && env[left - 1] <= env[left] + 0.5)
                left--;
            int right = p;
            while (right < end - 1 && env[right] > dropTarget && env[right + 1] <= env[right] + 0.5)
                right++;

            double riseMs = Math.Max((p - left) * 10.0, 5.0);
            double fallMs = Math.Max((right - p) * 10.0, 5.0);
            ratios.Add(riseMs / fallMs);
        }

        ratios.Sort();
        return ratios[ratios.Count / 2];
    }

    private static double[] ComputeFrameRmsDb(float[] samples, int frameLen, int hop)
    {
        if (samples.Length <= frameLen)
            return [LinearToDbfs(ComputeRmsLinear(samples))];

        int count = ((samples.Length - frameLen) / hop) + 1;
        var res = new double[count];
        for (int f = 0; f < count; f++)
        {
            int offset = f * hop;
            double sum = 0;
            for (int i = 0; i < frameLen; i++)
            {
                double v = samples[offset + i];
                sum += v * v;
            }
            res[f] = LinearToDbfs(Math.Sqrt(sum / frameLen));
        }
        return res;
    }

    private static double[] ComputeAveragePowerSpectrum(float[] samples, int fftSize, int hopSize)
    {
        var window = new double[fftSize];
        double winNormSq = 0;
        for (int n = 0; n < fftSize; n++)
        {
            window[n] = 0.5 * (1.0 - Math.Cos(2.0 * Math.PI * n / (fftSize - 1)));
            winNormSq += window[n] * window[n];
        }

        int halfBins = (fftSize / 2) + 1;
        var accum = new double[halfBins];
        int frames = 0;

        var re = new double[fftSize];
        var im = new double[fftSize];

        int maxStart = Math.Max(0, samples.Length - fftSize);
        for (int start = 0; start <= maxStart; start += hopSize)
        {
            Array.Clear(re);
            Array.Clear(im);
            int copyCount = Math.Min(fftSize, samples.Length - start);
            for (int i = 0; i < copyCount; i++)
                re[i] = samples[start + i] * window[i];

            FftRadix2(re, im);

            for (int k = 0; k < halfBins; k++)
            {
                double magSq = (re[k] * re[k] + im[k] * im[k]) / winNormSq;
                if (k > 0 && k < fftSize / 2)
                    magSq *= 2.0; // single-sided power
                accum[k] += magSq;
            }
            frames++;
            if (samples.Length <= fftSize)
                break;
        }

        if (frames > 1)
        {
            for (int k = 0; k < halfBins; k++)
                accum[k] /= frames;
        }

        return accum;
    }

    private static void FftRadix2(double[] re, double[] im)
    {
        int n = re.Length;
        for (int i = 1, j = 0; i < n; i++)
        {
            int bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1)
                j ^= bit;
            j ^= bit;
            if (i < j)
            {
                (re[i], re[j]) = (re[j], re[i]);
                (im[i], im[j]) = (im[j], im[i]);
            }
        }

        for (int len = 2; len <= n; len <<= 1)
        {
            double ang = -2.0 * Math.PI / len;
            double wlenRe = Math.Cos(ang);
            double wlenIm = Math.Sin(ang);
            for (int i = 0; i < n; i += len)
            {
                double wRe = 1.0;
                double wIm = 0.0;
                int half = len >> 1;
                for (int j = 0; j < half; j++)
                {
                    int u = i + j;
                    int v = u + half;
                    double tRe = re[v] * wRe - im[v] * wIm;
                    double tIm = re[v] * wIm + im[v] * wRe;
                    re[v] = re[u] - tRe;
                    im[v] = im[u] - tIm;
                    re[u] += tRe;
                    im[u] += tIm;

                    double nextWRe = wRe * wlenRe - wIm * wlenIm;
                    wIm = wRe * wlenIm + wIm * wlenRe;
                    wRe = nextWRe;
                }
            }
        }
    }

    private static double SumBandEnergy(double[] power, double binHz, double minHz, double maxHz)
    {
        int lo = Math.Max(1, (int)Math.Ceiling(minHz / binHz));
        int hi = Math.Min(power.Length - 1, (int)Math.Floor(maxHz / binHz));
        double sum = 0;
        for (int b = lo; b <= hi; b++)
            sum += power[b];
        return sum;
    }

    private static double MeanBandDb(double[] power, double binHz, double minHz, double maxHz)
    {
        int lo = Math.Max(1, (int)Math.Ceiling(minHz / binHz));
        int hi = Math.Min(power.Length - 1, (int)Math.Floor(maxHz / binHz));
        if (hi < lo)
            return -120.0;
        double sum = 0;
        for (int b = lo; b <= hi; b++)
            sum += power[b];
        double mean = sum / (hi - lo + 1);
        return 10.0 * Math.Log10(Math.Max(mean, 1e-18));
    }

    private static double ComputeRmsLinear(ReadOnlySpan<float> samples)
    {
        if (samples.Length == 0) return 0;
        double sum = 0;
        for (int i = 0; i < samples.Length; i++)
            sum += (double)samples[i] * samples[i];
        return Math.Sqrt(sum / samples.Length);
    }

    private static double LinearToDbfs(double linear) =>
        linear <= 1e-10 ? -120.0 : 20.0 * Math.Log10(linear);

    private static double PercentileSorted(double[] sorted, double p)
    {
        if (sorted.Length == 0) return -120.0;
        int idx = Math.Clamp((int)Math.Floor(p * (sorted.Length - 1)), 0, sorted.Length - 1);
        return sorted[idx];
    }

    private static bool TryReadRiffWavMono44100(string path, out float[] samples)
    {
        samples = [];
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var br = new BinaryReader(fs);

        if (fs.Length < 44) return false;
        var riff = br.ReadBytes(4);
        if (riff[0] != 'R' || riff[1] != 'I' || riff[2] != 'F' || riff[3] != 'F') return false;
        br.ReadInt32(); // file size
        var wave = br.ReadBytes(4);
        if (wave[0] != 'W' || wave[1] != 'A' || wave[2] != 'V' || wave[3] != 'E') return false;

        ushort formatTag = 0;
        ushort channels = 0;
        int sampleRate = 0;
        ushort bitsPerSample = 0;
        byte[]? dataBytes = null;

        while (fs.Position + 8 <= fs.Length)
        {
            var chunkId = new string(br.ReadChars(4));
            int chunkSize = br.ReadInt32();
            if (chunkSize < 0 || fs.Position + chunkSize > fs.Length)
                return false;

            if (chunkId == "fmt ")
            {
                if (chunkSize < 16) return false;
                formatTag = br.ReadUInt16();
                channels = br.ReadUInt16();
                sampleRate = br.ReadInt32();
                br.ReadInt32(); // byte rate
                br.ReadUInt16(); // block align
                bitsPerSample = br.ReadUInt16();
                int remaining = chunkSize - 16;
                if (formatTag == 0xFFFE && remaining >= 24)
                {
                    br.ReadBytes(8); // validBits + channelMask
                    var subFmt = br.ReadBytes(16);
                    var guid = new Guid(subFmt);
                    if (guid == new Guid("00000001-0000-0010-8000-00aa00389b71"))
                        formatTag = 1;
                    else if (guid == new Guid("00000003-0000-0010-8000-00aa00389b71"))
                        formatTag = 3;
                    remaining -= 24;
                }
                if (remaining > 0)
                    br.ReadBytes(remaining);
            }
            else if (chunkId == "data")
            {
                dataBytes = br.ReadBytes(chunkSize);
            }
            else
            {
                fs.Position += chunkSize;
            }

            if ((chunkSize & 1) == 1 && fs.Position < fs.Length)
                fs.Position++;
        }

        if (dataBytes is null || sampleRate != TargetSampleRate || channels < 1)
            return false;

        if (formatTag == 1 && bitsPerSample == 16)
        {
            int frameCount = dataBytes.Length / (2 * channels);
            samples = new float[frameCount];
            var span = dataBytes.AsSpan();
            for (int f = 0; f < frameCount; f++)
            {
                double acc = 0;
                for (int c = 0; c < channels; c++)
                {
                    short val = BinaryPrimitives.ReadInt16LittleEndian(span.Slice((f * channels + c) * 2, 2));
                    acc += val / 32768.0;
                }
                samples[f] = (float)(acc / channels);
            }
            return true;
        }

        if (formatTag == 3 && bitsPerSample == 32)
        {
            int frameCount = dataBytes.Length / (4 * channels);
            samples = new float[frameCount];
            var span = dataBytes.AsSpan();
            for (int f = 0; f < frameCount; f++)
            {
                double acc = 0;
                for (int c = 0; c < channels; c++)
                {
                    float val = BinaryPrimitives.ReadSingleLittleEndian(span.Slice((f * channels + c) * 4, 4));
                    acc += val;
                }
                samples[f] = (float)(acc / channels);
            }
            return true;
        }

        return false;
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunProcessTextAsync(string exe, string[] args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var a in args)
            psi.ArgumentList.Add(a);

        using var proc = new Process { StartInfo = psi };
        if (!proc.Start())
            throw new XunitException($"Failed to start '{exe}'.");

        var outTask = proc.StandardOutput.ReadToEndAsync();
        var errTask = proc.StandardError.ReadToEndAsync();
        await Task.WhenAll(outTask, errTask);
        await proc.WaitForExitAsync();
        return (proc.ExitCode, outTask.Result, errTask.Result);
    }
}
