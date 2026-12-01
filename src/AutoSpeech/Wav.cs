using System.Buffers.Binary;

namespace AutoSpeech;

/// <summary>Read and write 16-bit PCM WAV files. The daemon plays everything at one format,
/// mono 16-bit at <see cref="SampleRate"/>; other rates are resampled (linear) on read.</summary>
public static class Wav
{
    public const int SampleRate = 24000;

    public static short[] ReadMono(string path)
    {
        var bytes = File.ReadAllBytes(path);
        if (bytes.Length < 12 || BinaryPrimitives.ReadUInt32BigEndian(bytes) != 0x52494646) // RIFF
            throw new InvalidDataException($"not a WAV file: {path}");
        int channels = 1, rate = SampleRate, bits = 16, pos = 12;
        while (pos + 8 <= bytes.Length)
        {
            var id = System.Text.Encoding.ASCII.GetString(bytes, pos, 4);
            var size = (int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(pos + 4));
            var body = pos + 8;
            if (id == "fmt ")
            {
                channels = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(body + 2));
                rate = (int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(body + 4));
                bits = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(body + 14));
            }
            else if (id == "data")
            {
                if (bits != 16) throw new InvalidDataException($"only 16-bit WAV is supported ({bits}-bit): {path}");
                var len = Math.Min(size, bytes.Length - body);
                if (size == 0 || size == unchecked((int)0xFFFFFFFF)) len = bytes.Length - body;
                var frames = len / 2 / channels;
                var mono = new short[frames];
                for (var f = 0; f < frames; f++)
                {
                    var sum = 0;
                    for (var c = 0; c < channels; c++)
                        sum += BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(body + (f * channels + c) * 2));
                    mono[f] = (short)(sum / channels);
                }
                return rate == SampleRate ? mono : Resample(mono, rate, SampleRate);
            }
            pos = body + size + (size & 1);
        }
        throw new InvalidDataException($"WAV has no data chunk: {path}");
    }

    public static short[] Resample(short[] input, int from, int to)
    {
        if (input.Length == 0 || from == to) return input;
        var outLen = (int)((long)input.Length * to / from);
        var output = new short[outLen];
        for (var i = 0; i < outLen; i++)
        {
            var src = (double)i * from / to;
            var i0 = (int)src;
            var i1 = Math.Min(i0 + 1, input.Length - 1);
            var t = src - i0;
            output[i] = (short)(input[i0] * (1 - t) + input[i1] * t);
        }
        return output;
    }

    public static void WriteMono(string path, short[] samples, int rate = SampleRate)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var dataLen = samples.Length * 2;
        var buf = new byte[44 + dataLen];
        var s = buf.AsSpan();
        "RIFF"u8.CopyTo(s);
        BinaryPrimitives.WriteUInt32LittleEndian(s[4..], (uint)(36 + dataLen));
        "WAVE"u8.CopyTo(s[8..]);
        "fmt "u8.CopyTo(s[12..]);
        BinaryPrimitives.WriteUInt32LittleEndian(s[16..], 16);
        BinaryPrimitives.WriteUInt16LittleEndian(s[20..], 1);
        BinaryPrimitives.WriteUInt16LittleEndian(s[22..], 1);
        BinaryPrimitives.WriteUInt32LittleEndian(s[24..], (uint)rate);
        BinaryPrimitives.WriteUInt32LittleEndian(s[28..], (uint)(rate * 2));
        BinaryPrimitives.WriteUInt16LittleEndian(s[32..], 2);
        BinaryPrimitives.WriteUInt16LittleEndian(s[34..], 16);
        "data"u8.CopyTo(s[36..]);
        BinaryPrimitives.WriteUInt32LittleEndian(s[40..], (uint)dataLen);
        for (var i = 0; i < samples.Length; i++) BinaryPrimitives.WriteInt16LittleEndian(s[(44 + i * 2)..], samples[i]);
        var tmp = path + ".partial";
        File.WriteAllBytes(tmp, buf);
        File.Move(tmp, path, overwrite: true);
    }

    public static double Seconds(int samples) => samples / (double)SampleRate;
}
