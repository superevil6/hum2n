using System;
using System.IO;
using System.Text;

namespace hum2n.Services.Transcription;

public static class WavReader
{
    public static (float[] samples, int sampleRate) ReadMonoFloat(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var br = new BinaryReader(fs, Encoding.ASCII, leaveOpen: false);

        if (new string(br.ReadChars(4)) != "RIFF")
            throw new InvalidDataException("not a RIFF file");
        br.ReadUInt32();
        if (new string(br.ReadChars(4)) != "WAVE")
            throw new InvalidDataException("not a WAVE file");

        ushort fmtTag = 0, channels = 0, bitsPerSample = 0;
        uint sampleRate = 0;
        long dataOffset = 0;
        uint dataSize = 0;
        var fmtSeen = false;

        while (fs.Position + 8 <= fs.Length)
        {
            var id = new string(br.ReadChars(4));
            var size = br.ReadUInt32();
            var start = fs.Position;
            if (id == "fmt ")
            {
                fmtTag = br.ReadUInt16();
                channels = br.ReadUInt16();
                sampleRate = br.ReadUInt32();
                br.ReadUInt32(); // byte rate
                br.ReadUInt16(); // block align
                bitsPerSample = br.ReadUInt16();
                fmtSeen = true;
                fs.Position = start + size;
            }
            else if (id == "data")
            {
                dataOffset = fs.Position;
                dataSize = size;
                break;
            }
            else
            {
                fs.Position = start + size;
            }
        }

        if (!fmtSeen) throw new InvalidDataException("WAV missing fmt chunk");
        if (dataSize == 0) throw new InvalidDataException("WAV missing data chunk");
        if (channels == 0) throw new InvalidDataException("WAV reports 0 channels");
        if (sampleRate == 0) throw new InvalidDataException("WAV reports 0 sample rate");

        var bytesPerSample = bitsPerSample / 8;
        var frameBytes = bytesPerSample * channels;
        var frames = (int)(dataSize / frameBytes);

        fs.Position = dataOffset;
        var raw = new byte[dataSize];
        fs.ReadExactly(raw);

        var mono = new float[frames];

        switch (fmtTag, bitsPerSample)
        {
            case (3, 32):
                ReadFloat32(raw, channels, frames, mono);
                break;
            case (1, 16):
                ReadInt16(raw, channels, frames, mono);
                break;
            case (1, 24):
                ReadInt24(raw, channels, frames, mono);
                break;
            case (1, 32):
                ReadInt32(raw, channels, frames, mono);
                break;
            default:
                throw new NotSupportedException(
                    $"Unsupported WAV format: tag=0x{fmtTag:X4}, bitsPerSample={bitsPerSample}");
        }

        return (mono, (int)sampleRate);
    }

    private static void ReadFloat32(byte[] raw, int channels, int frames, float[] mono)
    {
        var samples = new float[raw.Length / 4];
        Buffer.BlockCopy(raw, 0, samples, 0, raw.Length);
        if (channels == 1)
        {
            Array.Copy(samples, mono, frames);
            return;
        }
        for (var i = 0; i < frames; i++)
        {
            float sum = 0;
            for (var c = 0; c < channels; c++) sum += samples[i * channels + c];
            mono[i] = sum / channels;
        }
    }

    private static void ReadInt16(byte[] raw, int channels, int frames, float[] mono)
    {
        const float scale = 1f / 32768f;
        for (var i = 0; i < frames; i++)
        {
            float sum = 0;
            for (var c = 0; c < channels; c++)
            {
                var off = (i * channels + c) * 2;
                var s = (short)(raw[off] | (raw[off + 1] << 8));
                sum += s * scale;
            }
            mono[i] = sum / channels;
        }
    }

    private static void ReadInt24(byte[] raw, int channels, int frames, float[] mono)
    {
        const float scale = 1f / 8388608f;
        for (var i = 0; i < frames; i++)
        {
            float sum = 0;
            for (var c = 0; c < channels; c++)
            {
                var off = (i * channels + c) * 3;
                var s = raw[off] | (raw[off + 1] << 8) | (raw[off + 2] << 16);
                if ((s & 0x800000) != 0) s |= unchecked((int)0xFF000000);
                sum += s * scale;
            }
            mono[i] = sum / channels;
        }
    }

    private static void ReadInt32(byte[] raw, int channels, int frames, float[] mono)
    {
        const float scale = 1f / 2147483648f;
        for (var i = 0; i < frames; i++)
        {
            float sum = 0;
            for (var c = 0; c < channels; c++)
            {
                var off = (i * channels + c) * 4;
                var s = raw[off] | (raw[off + 1] << 8) | (raw[off + 2] << 16) | (raw[off + 3] << 24);
                sum += s * scale;
            }
            mono[i] = sum / channels;
        }
    }
}
