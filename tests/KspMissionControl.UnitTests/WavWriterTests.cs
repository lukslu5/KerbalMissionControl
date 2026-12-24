using System;
using System.IO;
using System.Text;
using KspMissionControl.Companion.Audio;
using Xunit;

namespace KspMissionControl.UnitTests;

public sealed class WavWriterTests
{
    [Fact]
    public void ToBytesAndReadFromBytes_Mono44100_RoundTripsWithin16BitPrecision()
    {
        float[] input = AudioTestHelpers.GenerateSine(1000.0, 0.25, amplitude: 0.7f, sampleRate: 44100);
        byte[] wav = WavWriter.ToBytes(input, sampleRate: 44100, channels: 1);

        Assert.Equal("RIFF", Encoding.ASCII.GetString(wav, 0, 4));
        Assert.Equal("WAVE", Encoding.ASCII.GetString(wav, 8, 4));
        Assert.Equal(44 + input.Length * 2, wav.Length);

        WavData read = WavWriter.ReadFromBytes(wav);
        Assert.Equal(44100, read.SampleRate);
        Assert.Equal(1, read.Channels);
        Assert.Equal(input.Length, read.Samples.Length);

        for (int i = 0; i < input.Length; i++)
        {
            Assert.InRange(Math.Abs(input[i] - read.Samples[i]), 0f, 1e-4f);
        }
    }

    [Fact]
    public void ToBytesAndReadFromBytes_Stereo48000_RoundTripsCleanly()
    {
        int frames = 4800; // 0.1 s
        float[] stereo = new float[frames * 2];
        for (int i = 0; i < frames; i++)
        {
            stereo[i * 2] = 0.5f * MathF.Sin(2f * MathF.PI * 440f * i / 48000f);
            stereo[i * 2 + 1] = 0.4f * MathF.Cos(2f * MathF.PI * 880f * i / 48000f);
        }

        byte[] wav = WavWriter.ToBytes(stereo, sampleRate: 48000, channels: 2);
        WavData read = WavWriter.ReadFromBytes(wav);

        Assert.Equal(48000, read.SampleRate);
        Assert.Equal(2, read.Channels);
        Assert.Equal(stereo.Length, read.Samples.Length);

        for (int i = 0; i < stereo.Length; i++)
        {
            Assert.InRange(Math.Abs(stereo[i] - read.Samples[i]), 0f, 1e-4f);
        }
    }

    [Fact]
    public void ToBytes_SanitizesNaNInfinityAndClampsOutOfRange_AndHandlesEmptyBuffer()
    {
        float[] emptyWav = Array.Empty<float>();
        byte[] emptyBytes = WavWriter.ToBytes(emptyWav);
        Assert.Equal(44, emptyBytes.Length);
        WavData emptyRead = WavWriter.ReadFromBytes(emptyBytes);
        Assert.Empty(emptyRead.Samples);

        float[] dirty = { float.NaN, float.PositiveInfinity, float.NegativeInfinity, 2.5f, -3.0f, 0.25f };
        byte[] dirtyBytes = WavWriter.ToBytes(dirty);
        WavData clean = WavWriter.ReadFromBytes(dirtyBytes);

        Assert.Equal(6, clean.Samples.Length);
        Assert.Equal(0f, clean.Samples[0]);
        Assert.Equal(0f, clean.Samples[1]);
        Assert.Equal(0f, clean.Samples[2]);
        Assert.InRange(clean.Samples[3], 0.99f, 1.0f);
        Assert.InRange(clean.Samples[4], -1.0f, -0.99f);
        Assert.InRange(Math.Abs(clean.Samples[5] - 0.25f), 0f, 1e-4f);
    }

    [Fact]
    public void WriteToStream_LeavesStreamOpen_AndReadSkipsOddLengthJunkChunks()
    {
        float[] samples = AudioTestHelpers.GenerateSine(523.25, 0.05, 0.5f);
        using var stream = new MemoryStream();
        WavWriter.WriteToStream(stream, samples);
        Assert.True(stream.CanRead);

        // Construct WAV with a 5-byte (odd!) JUNK chunk inserted between fmt and data.
        byte[] standard = stream.ToArray();
        using var custom = new MemoryStream();
        using (var bw = new BinaryWriter(custom, Encoding.ASCII, leaveOpen: true))
        {
            bw.Write(standard, 0, 36); // RIFF + WAVE + fmt (24 bytes)
            bw.Write(Encoding.ASCII.GetBytes("JUNK"));
            bw.Write(5); // odd chunk size
            bw.Write(new byte[] { 1, 2, 3, 4, 5 });
            bw.Write((byte)0); // RIFF word-alignment pad byte
            bw.Write(standard, 36, standard.Length - 36); // data chunk
        }

        custom.Position = 0;
        WavData parsed = WavWriter.ReadFromStream(custom);
        Assert.Equal(samples.Length, parsed.Samples.Length);
        Assert.InRange(Math.Abs(samples[100] - parsed.Samples[100]), 0f, 1e-4f);
    }

    [Fact]
    public void WriteToFileAndReadFromFile_RoundTrips_AndValidationThrowsExpectedExceptions()
    {
        string tempDir = Path.Combine(AppContext.BaseDirectory, "kmc_wav_tests_" + Guid.NewGuid().ToString("N"));
        string filePath = Path.Combine(tempDir, "nested", "test.wav");
        try
        {
            float[] samples = AudioTestHelpers.GenerateSine(2524.0, 0.1, 0.2f);
            WavWriter.WriteToFile(filePath, samples);
            Assert.True(File.Exists(filePath));

            WavData read = WavWriter.ReadFromFile(filePath);
            Assert.Equal(44100, read.SampleRate);
            Assert.Equal(samples.Length, read.Samples.Length);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }

        Assert.Throws<ArgumentOutOfRangeException>(() => WavWriter.ToBytes(new float[10], sampleRate: 1000, channels: 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => WavWriter.ToBytes(new float[10], sampleRate: 44100, channels: 3));
        Assert.Throws<ArgumentException>(() => WavWriter.ToBytes(new float[5], sampleRate: 44100, channels: 2));
        Assert.Throws<InvalidDataException>(() => WavWriter.ReadFromBytes(Encoding.ASCII.GetBytes("NOT_A_WAV_FILE")));
    }

    [Fact]
    public void ReadFromBytes_AndNonSeekableStream_ForgedGiantDataChunkSize_ThrowsInvalidDataNotOom()
    {
        // Build valid minimal 44-byte header + 8 trailing bytes = 52 bytes, then forge 'data' chunkSize = 0x7FFFFFFE
        byte[] valid = WavWriter.ToBytes(new float[4], sampleRate: 44100, channels: 1);
        byte[] forged = new byte[52];
        Array.Copy(valid, 0, forged, 0, Math.Min(valid.Length, forged.Length));
        BitConverter.GetBytes(0x7FFFFFFE).CopyTo(forged, 40);

        Assert.Throws<InvalidDataException>(() => WavWriter.ReadFromBytes(forged));

        using var nonSeekable = new NonSeekableChunkedReadStream(forged, maxBytesPerRead: 7);
        Assert.Throws<InvalidDataException>(() => WavWriter.ReadFromStream(nonSeekable));
    }

    [Fact]
    public void ReadFromBytes_OddTrailingChunkMissingPadByte_ThrowsInvalidDataNotEndOfStream()
    {
        byte[] standard = WavWriter.ToBytes(new float[] { 0.1f, -0.1f }, sampleRate: 44100, channels: 1);
        using var ms = new MemoryStream();
        using (var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true))
        {
            bw.Write(standard, 0, 36); // RIFF + WAVE + fmt
            bw.Write(Encoding.ASCII.GetBytes("JUNK"));
            bw.Write(3); // odd size
            bw.Write(new byte[] { 10, 20, 30 }); // NO pad byte -> truncated right at EOF
        }

        byte[] truncatedPad = ms.ToArray();
        Assert.Throws<InvalidDataException>(() => WavWriter.ReadFromBytes(truncatedPad));
    }

    [Fact]
    public void ReadFromStream_NonSeekablePartialReads_ParsesSamplesCorrectly()
    {
        float[] input = AudioTestHelpers.GenerateSine(440.0, 0.05, amplitude: 0.6f, sampleRate: 44100);
        byte[] wav = WavWriter.ToBytes(input, sampleRate: 44100, channels: 1);

        // Force odd-sized partial reads (7 bytes per Read call) on a non-seekable stream
        using var nonSeekable = new NonSeekableChunkedReadStream(wav, maxBytesPerRead: 7);
        WavData parsed = WavWriter.ReadFromStream(nonSeekable);

        Assert.Equal(44100, parsed.SampleRate);
        Assert.Equal(1, parsed.Channels);
        Assert.Equal(input.Length, parsed.Samples.Length);
        for (int i = 0; i < input.Length; i++)
        {
            Assert.InRange(Math.Abs(input[i] - parsed.Samples[i]), 0f, 1e-4f);
        }
    }

    private sealed class NonSeekableChunkedReadStream : Stream
    {
        private readonly byte[] _data;
        private readonly int _maxBytesPerRead;
        private int _pos;

        public NonSeekableChunkedReadStream(byte[] data, int maxBytesPerRead)
        {
            _data = data;
            _maxBytesPerRead = maxBytesPerRead;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            int remaining = _data.Length - _pos;
            if (remaining <= 0)
            {
                return 0;
            }
            int toCopy = Math.Min(remaining, Math.Min(count, _maxBytesPerRead));
            Array.Copy(_data, _pos, buffer, offset, toCopy);
            _pos += toCopy;
            return toCopy;
        }
    }
}
