using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace KspMissionControl.Companion.Audio;

public readonly record struct WavData(float[] Samples, int SampleRate, int Channels);

public static class WavWriter
{
    public static byte[] ToBytes(ReadOnlySpan<float> samples, int sampleRate = 44100, int channels = 1)
    {
        ValidateWriteParams(samples, sampleRate, channels);
        using var ms = new MemoryStream(44 + samples.Length * 2);
        WriteToStream(ms, samples, sampleRate, channels);
        return ms.ToArray();
    }

    public static void WriteToStream(Stream output, ReadOnlySpan<float> samples, int sampleRate = 44100, int channels = 1)
    {
        ArgumentNullException.ThrowIfNull(output);
        ValidateWriteParams(samples, sampleRate, channels);

        const short bitsPerSample = 16;
        short blockAlign = (short)(channels * (bitsPerSample / 8));
        int byteRate = sampleRate * blockAlign;
        int dataByteSize = samples.Length * 2;
        int riffChunkSize = 36 + dataByteSize;

        using var writer = new BinaryWriter(output, Encoding.ASCII, leaveOpen: true);

        writer.Write(Encoding.ASCII.GetBytes("RIFF"));
        writer.Write(riffChunkSize);
        writer.Write(Encoding.ASCII.GetBytes("WAVE"));

        // fmt chunk
        writer.Write(Encoding.ASCII.GetBytes("fmt "));
        writer.Write(16); // PCM subchunk size
        writer.Write((short)1); // AudioFormat = 1 (PCM)
        writer.Write((short)channels);
        writer.Write(sampleRate);
        writer.Write(byteRate);
        writer.Write(blockAlign);
        writer.Write(bitsPerSample);

        // data chunk
        writer.Write(Encoding.ASCII.GetBytes("data"));
        writer.Write(dataByteSize);

        for (int i = 0; i < samples.Length; i++)
        {
            float s = samples[i];
            if (float.IsNaN(s) || float.IsInfinity(s))
            {
                s = 0f;
            }
            float clamped = Math.Clamp(s, -1.0f, 1.0f);
            short pcm = (short)Math.Clamp((int)Math.Round(clamped * 32767f), short.MinValue, short.MaxValue);
            writer.Write(pcm);
        }

        writer.Flush();
    }

    public static void WriteToFile(string filePath, ReadOnlySpan<float> samples, int sampleRate = 44100, int channels = 1)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new ArgumentException("File path must not be empty.", nameof(filePath));
        }

        string? dir = Path.GetDirectoryName(Path.GetFullPath(filePath));
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        using var fs = new FileStream(filePath, FileMode.Create, FileAccess.Write, FileShare.Read);
        WriteToStream(fs, samples, sampleRate, channels);
    }

    public static WavData ReadFromBytes(byte[] wavBytes)
    {
        ArgumentNullException.ThrowIfNull(wavBytes);
        using var ms = new MemoryStream(wavBytes, writable: false);
        return ReadFromStream(ms);
    }

    public static WavData ReadFromFile(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new ArgumentException("File path must not be empty.", nameof(filePath));
        }

        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        return ReadFromStream(fs);
    }

    public static WavData ReadFromStream(Stream input)
    {
        ArgumentNullException.ThrowIfNull(input);

        using var reader = new BinaryReader(input, Encoding.ASCII, leaveOpen: true);

        try
        {
            byte[] riffBytes = reader.ReadBytes(4);
            if (riffBytes.Length < 4 || Encoding.ASCII.GetString(riffBytes) != "RIFF")
            {
                throw new InvalidDataException("Missing RIFF header.");
            }

            _ = reader.ReadInt32(); // RIFF size
            byte[] waveBytes = reader.ReadBytes(4);
            if (waveBytes.Length < 4 || Encoding.ASCII.GetString(waveBytes) != "WAVE")
            {
                throw new InvalidDataException("Missing WAVE format identifier.");
            }

            bool foundFmt = false;
            short audioFormat = 0;
            short channels = 0;
            int sampleRate = 0;
            short bitsPerSample = 0;

            float[]? samples = null;

            while (true)
            {
                byte[] chunkIdBytes = reader.ReadBytes(4);
                if (chunkIdBytes.Length == 0)
                {
                    break;
                }
                if (chunkIdBytes.Length < 4)
                {
                    throw new InvalidDataException("Truncated RIFF chunk header.");
                }

                string chunkId = Encoding.ASCII.GetString(chunkIdBytes);
                int chunkSize = reader.ReadInt32();
                if (chunkSize < 0)
                {
                    throw new InvalidDataException($"Negative chunk size in '{chunkId}'.");
                }

                if (chunkId == "fmt ")
                {
                    if (chunkSize < 16)
                    {
                        throw new InvalidDataException("Invalid 'fmt ' chunk size.");
                    }

                    audioFormat = reader.ReadInt16();
                    channels = reader.ReadInt16();
                    sampleRate = reader.ReadInt32();
                    _ = reader.ReadInt32(); // byteRate
                    _ = reader.ReadInt16(); // blockAlign
                    bitsPerSample = reader.ReadInt16();

                    int extra = chunkSize - 16;
                    if (extra > 0)
                    {
                        SkipBytes(reader, extra);
                    }

                    if (audioFormat != 1 || bitsPerSample != 16 || (channels != 1 && channels != 2) || sampleRate < 8000 || sampleRate > 192000)
                    {
                        throw new InvalidDataException(
                            $"Unsupported WAV format: audioFormat={audioFormat}, bits={bitsPerSample}, channels={channels}, sampleRate={sampleRate}.");
                    }

                    foundFmt = true;
                }
                else if (chunkId == "data")
                {
                    if (!foundFmt)
                    {
                        throw new InvalidDataException("Encountered 'data' chunk before 'fmt ' chunk.");
                    }

                    if (chunkSize % (2 * channels) != 0)
                    {
                        throw new InvalidDataException("WAV 'data' chunk byte length is not aligned to sample frame size.");
                    }

                    samples = ReadPcm16Data(input, chunkSize);
                }
                else
                {
                    SkipBytes(reader, chunkSize);
                }

                // RIFF chunks are word-aligned (padded with 1 byte if odd size)
                if ((chunkSize & 1) == 1)
                {
                    if (input.ReadByte() == -1)
                    {
                        throw new InvalidDataException("Unexpected end of stream while reading RIFF chunk pad byte.");
                    }
                }

                if (foundFmt && samples != null)
                {
                    break;
                }
            }

            if (!foundFmt || samples == null)
            {
                throw new InvalidDataException("WAV stream missing required 'fmt ' or 'data' chunk.");
            }

            return new WavData(samples, sampleRate, channels);
        }
        catch (EndOfStreamException ex)
        {
            throw new InvalidDataException("Unexpected end of WAV stream.", ex);
        }
    }

    private static void ValidateWriteParams(ReadOnlySpan<float> samples, int sampleRate, int channels)
    {
        if (sampleRate < 8000 || sampleRate > 192000)
        {
            throw new ArgumentOutOfRangeException(nameof(sampleRate), sampleRate, "Sample rate must be between 8000 and 192000 Hz.");
        }

        if (channels != 1 && channels != 2)
        {
            throw new ArgumentOutOfRangeException(nameof(channels), channels, "Channels must be 1 (mono) or 2 (stereo).");
        }

        if (channels == 2 && (samples.Length % 2) != 0)
        {
            throw new ArgumentException("Stereo sample buffer length must be even.", nameof(samples));
        }
    }

    private static float[] ReadPcm16Data(Stream input, int chunkSize)
    {
        if (chunkSize == 0)
        {
            return Array.Empty<float>();
        }

        const int maxBufferBytes = 65536;

        if (input.CanSeek)
        {
            long remaining = input.Length - input.Position;
            if (chunkSize > remaining)
            {
                throw new InvalidDataException("Truncated WAV 'data' chunk.");
            }

            int sampleCount = chunkSize / 2;
            float[] samples = new float[sampleCount];
            byte[] buf = new byte[Math.Min(chunkSize, maxBufferBytes)];
            int bytesRemaining = chunkSize;
            int sampleOffset = 0;
            int carry = -1;

            while (bytesRemaining > 0)
            {
                int toRead = Math.Min(buf.Length, bytesRemaining);
                int n = input.Read(buf, 0, toRead);
                if (n == 0)
                {
                    throw new InvalidDataException("Truncated WAV 'data' chunk.");
                }

                bytesRemaining -= n;
                int idx = 0;
                if (carry >= 0)
                {
                    short pcm = (short)(carry | (buf[0] << 8));
                    samples[sampleOffset++] = pcm / 32768f;
                    carry = -1;
                    idx = 1;
                }

                while (idx + 1 < n)
                {
                    short pcm = (short)(buf[idx] | (buf[idx + 1] << 8));
                    samples[sampleOffset++] = pcm / 32768f;
                    idx += 2;
                }

                if (idx < n)
                {
                    carry = buf[idx];
                }
            }

            return samples;
        }
        else
        {
            var sampleList = new List<float>();
            byte[] buf = new byte[maxBufferBytes];
            int bytesRemaining = chunkSize;
            int carry = -1;

            while (bytesRemaining > 0)
            {
                int toRead = Math.Min(buf.Length, bytesRemaining);
                int n = input.Read(buf, 0, toRead);
                if (n == 0)
                {
                    throw new InvalidDataException("Truncated WAV 'data' chunk.");
                }

                bytesRemaining -= n;
                int idx = 0;
                if (carry >= 0)
                {
                    short pcm = (short)(carry | (buf[0] << 8));
                    sampleList.Add(pcm / 32768f);
                    carry = -1;
                    idx = 1;
                }

                while (idx + 1 < n)
                {
                    short pcm = (short)(buf[idx] | (buf[idx + 1] << 8));
                    sampleList.Add(pcm / 32768f);
                    idx += 2;
                }

                if (idx < n)
                {
                    carry = buf[idx];
                }
            }

            return sampleList.ToArray();
        }
    }

    private static void SkipBytes(BinaryReader reader, int count)
    {
        if (count <= 0)
        {
            return;
        }

        if (reader.BaseStream.CanSeek)
        {
            long remaining = reader.BaseStream.Length - reader.BaseStream.Position;
            if (remaining < count)
            {
                throw new InvalidDataException("Unexpected end of stream while skipping RIFF chunk.");
            }
            reader.BaseStream.Seek(count, SeekOrigin.Current);
        }
        else
        {
            byte[] scratch = new byte[Math.Min(count, 65536)];
            int remaining = count;
            while (remaining > 0)
            {
                int toRead = Math.Min(scratch.Length, remaining);
                int n = reader.BaseStream.Read(scratch, 0, toRead);
                if (n == 0)
                {
                    throw new InvalidDataException("Unexpected end of stream while skipping RIFF chunk.");
                }
                remaining -= n;
            }
        }
    }
}
