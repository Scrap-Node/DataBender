using System.Buffers.Binary;

namespace DataBender.Core;

/// <summary>Lecture/écriture d'échantillons PCM, normalisés en [-1, 1].</summary>
public static class PcmCodec
{
    public static int BytesPerSample(WavFormat fmt) => Math.Max(1, fmt.BitsPerSample / 8);

    public static int FrameSize(WavFormat fmt) => BytesPerSample(fmt) * Math.Max(1, fmt.Channels);

    /// <summary>Nombre de frames réellement présentes dans le buffer.</summary>
    public static int FrameCount(int dataLength, WavFormat fmt)
    {
        int fs = FrameSize(fmt);
        return fs > 0 ? Math.Max(0, dataLength / fs) : 0;
    }

    public static float Read(ReadOnlySpan<byte> s, WavFormat fmt)
    {
        switch (fmt.BitsPerSample)
        {
            case 8:
                return (s[0] - 128) / 128f; // WAV 8 bits = non signé
            case 16:
                return BinaryPrimitives.ReadInt16LittleEndian(s) / 32768f;
            case 24:
            {
                int v = s[0] | (s[1] << 8) | (s[2] << 16);
                if ((v & 0x800000) != 0) v |= unchecked((int)0xFF000000); // extension de signe
                return v / 8388608f;
            }
            case 32:
                return fmt.AudioFormat == 3
                    ? BinaryPrimitives.ReadSingleLittleEndian(s)
                    : BinaryPrimitives.ReadInt32LittleEndian(s) / 2147483648f;
            default:
                return 0f;
        }
    }

    public static void Write(Span<byte> dst, WavFormat fmt, float value)
    {
        float v = Math.Clamp(value, -1f, 1f);
        switch (fmt.BitsPerSample)
        {
            case 8:
                dst[0] = (byte)Math.Clamp((int)MathF.Round(v * 128f) + 128, 0, 255);
                break;
            case 16:
                BinaryPrimitives.WriteInt16LittleEndian(dst, (short)Math.Clamp((int)MathF.Round(v * 32767f), short.MinValue, short.MaxValue));
                break;
            case 24:
            {
                int i = Math.Clamp((int)MathF.Round(v * 8388607f), -8388608, 8388607);
                dst[0] = (byte)(i & 0xFF);
                dst[1] = (byte)((i >> 8) & 0xFF);
                dst[2] = (byte)((i >> 16) & 0xFF);
                break;
            }
            case 32:
                if (fmt.AudioFormat == 3)
                    BinaryPrimitives.WriteSingleLittleEndian(dst, v);
                else
                    BinaryPrimitives.WriteInt32LittleEndian(dst, (int)Math.Clamp((double)v * 2147483647.0, int.MinValue, int.MaxValue));
                break;
        }
    }
}
