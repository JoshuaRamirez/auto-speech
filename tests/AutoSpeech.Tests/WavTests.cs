using System.Buffers.Binary;

namespace AutoSpeech.Tests;

[Collection("env")]
public sealed class WavTests : IDisposable
{
    readonly TestEnv env = new();

    public void Dispose() => env.Dispose();

    static short[] Ramp(int n) => Enumerable.Range(0, n).Select(i => (short)((i * 37 % 20000) - 10000)).ToArray();

    /// <summary>A 16-bit PCM WAV with any channel count, interleaved frames given as [frame][channel].</summary>
    static byte[] BuildWav(short[][] frames, int channels, int rate, bool extraChunk = false)
    {
        var dataLen = frames.Length * channels * 2;
        var extra = extraChunk ? 8 + 3 + 1 : 0;
        var buf = new byte[44 + extra + dataLen];
        var s = buf.AsSpan();
        "RIFF"u8.CopyTo(s);
        BinaryPrimitives.WriteUInt32LittleEndian(s[4..], (uint)(36 + extra + dataLen));
        "WAVE"u8.CopyTo(s[8..]);
        "fmt "u8.CopyTo(s[12..]);
        BinaryPrimitives.WriteUInt32LittleEndian(s[16..], 16);
        BinaryPrimitives.WriteUInt16LittleEndian(s[20..], 1);
        BinaryPrimitives.WriteUInt16LittleEndian(s[22..], (ushort)channels);
        BinaryPrimitives.WriteUInt32LittleEndian(s[24..], (uint)rate);
        BinaryPrimitives.WriteUInt32LittleEndian(s[28..], (uint)(rate * channels * 2));
        BinaryPrimitives.WriteUInt16LittleEndian(s[32..], (ushort)(channels * 2));
        BinaryPrimitives.WriteUInt16LittleEndian(s[34..], 16);
        var at = 36;
        if (extraChunk)
        {
            "LIST"u8.CopyTo(s[at..]);
            BinaryPrimitives.WriteUInt32LittleEndian(s[(at + 4)..], 3); // odd size: padded to 4
            at += 12;
        }
        "data"u8.CopyTo(s[at..]);
        BinaryPrimitives.WriteUInt32LittleEndian(s[(at + 4)..], (uint)dataLen);
        at += 8;
        foreach (var f in frames)
            foreach (var v in f)
            {
                BinaryPrimitives.WriteInt16LittleEndian(s[at..], v);
                at += 2;
            }
        return buf;
    }

    [Fact]
    public void Write_then_read_round_trips_mono_at_48k()
    {
        var path = env.PathIn("out/a.wav");
        var samples = Ramp(Wav.SampleRate);
        Wav.WriteMono(path, samples);
        var bytes = File.ReadAllBytes(path);
        Assert.Equal(44 + samples.Length * 2, bytes.Length);
        Assert.Equal(48000u, BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(24, 4)));
        Assert.False(File.Exists(path + ".partial"));
        Assert.Equal(samples, Wav.ReadMono(path));
    }

    [Fact]
    public void Write_then_read_empty()
    {
        var path = env.PathIn("empty.wav");
        Wav.WriteMono(path, []);
        Assert.Empty(Wav.ReadMono(path));
    }

    [Fact]
    public void Stereo_is_averaged_to_mono()
    {
        var frames = new[] { new short[] { 1000, 3000 }, new short[] { -2000, 2000 }, new short[] { 32767, 32767 }, new short[] { -32768, -32768 } };
        var path = env.PathIn("stereo.wav");
        File.WriteAllBytes(path, BuildWav(frames, 2, Wav.SampleRate));
        Assert.Equal(new short[] { 2000, 0, 32767, -32768 }, Wav.ReadMono(path));
    }

    [Fact]
    public void Unknown_chunk_before_data_is_skipped()
    {
        var frames = new[] { new short[] { 5 }, new short[] { 6 } };
        var path = env.PathIn("list.wav");
        File.WriteAllBytes(path, BuildWav(frames, 1, Wav.SampleRate, extraChunk: true));
        Assert.Equal(new short[] { 5, 6 }, Wav.ReadMono(path));
    }

    [Fact]
    public void Read_24k_resamples_to_48k_double_length()
    {
        var path = env.PathIn("24k.wav");
        var samples = Ramp(24000);
        Wav.WriteMono(path, samples, 24000);
        var read = Wav.ReadMono(path);
        Assert.Equal(48000, read.Length);
        Assert.Equal(samples[0], read[0]);
        Assert.Equal(samples[1], read[2]);
        Assert.Equal(samples[100], read[200]);
    }

    [Fact]
    public void Read_96k_resamples_to_48k_half_length()
    {
        var path = env.PathIn("96k.wav");
        var samples = Ramp(96000);
        Wav.WriteMono(path, samples, 96000);
        var read = Wav.ReadMono(path);
        Assert.Equal(48000, read.Length);
        Assert.Equal(samples[0], read[0]);
        Assert.Equal(samples[2], read[1]);
        Assert.Equal(samples[200], read[100]);
    }

    [Fact]
    public void Resample_lengths()
    {
        Assert.Equal(24000, Wav.Resample(new short[22050], 22050, 24000).Length);
        Assert.Equal(12000, Wav.Resample(new short[24000], 48000, 24000).Length);
        Assert.Empty(Wav.Resample([], 48000, 24000));
        var same = new short[] { 1, 2, 3 };
        Assert.Same(same, Wav.Resample(same, 24000, 24000));
    }

    [Fact]
    public void Resample_up_interpolates_linearly()
    {
        var up = Wav.Resample([0, 100, 200], 12000, 24000);
        Assert.Equal(new short[] { 0, 50, 100, 150, 200, 200 }, up);
    }

    [Fact]
    public void Non_wav_is_rejected()
    {
        var path = env.PathIn("junk.wav");
        File.WriteAllText(path, "this is not a wav file at all");
        Assert.Throws<InvalidDataException>(() => Wav.ReadMono(path));
    }

    [Fact]
    public void Seconds_uses_sample_rate()
    {
        Assert.Equal(48000, Wav.SampleRate);
        Assert.Equal(1.5, Wav.Seconds(72000));
    }
}
