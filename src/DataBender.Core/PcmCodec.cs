using System.Buffers.Binary;

namespace DataBender.Core;

/// <summary>Lecture/écriture d'échantillons PCM, normalisés en [-1, 1].</summary>
public static class PcmCodec
{
    public static int BytesPerSample(WavFormat fmt) => Math.Max(1, fmt.BitsPerSample / 8);

    public static int FrameSize(WavFormat fmt) => BytesPerSample(fmt) * Math.Max(1, fmt.Channels);

    /// <summary>Nombre de frames réellement présentes dans le buffer.</summary>
    public static long FrameCount(long dataLength, WavFormat fmt)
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

    /// <summary>
    /// Inverse exacte de <see cref="Read"/> : mêmes facteurs (128, 32768,
    /// 8388608, 2^31), seule la borne haute est rognée d'un pas. L'ancienne
    /// version multipliait par 32767 / 8388607 : relu puis réécrit sans
    /// changement, tout échantillon au-delà de mi-échelle perdait un LSB —
    /// ce qui allumait la diff sur toute l'étendue d'une passe filtrée.
    /// </summary>
    public static void Write(Span<byte> dst, WavFormat fmt, float value)
    {
        float v = Math.Clamp(value, -1f, 1f);
        switch (fmt.BitsPerSample)
        {
            case 8:
                dst[0] = (byte)Math.Clamp((int)MathF.Round(v * 128f) + 128, 0, 255);
                break;
            case 16:
                BinaryPrimitives.WriteInt16LittleEndian(dst, (short)Math.Clamp((int)MathF.Round(v * 32768f), short.MinValue, short.MaxValue));
                break;
            case 24:
            {
                int i = Math.Clamp((int)MathF.Round(v * 8388608f), -8388608, 8388607);
                dst[0] = (byte)(i & 0xFF);
                dst[1] = (byte)((i >> 8) & 0xFF);
                dst[2] = (byte)((i >> 16) & 0xFF);
                break;
            }
            case 32:
                if (fmt.AudioFormat == 3)
                    BinaryPrimitives.WriteSingleLittleEndian(dst, v);
                else
                    BinaryPrimitives.WriteInt32LittleEndian(dst, (int)Math.Clamp(Math.Round((double)v * 2147483648.0), int.MinValue, int.MaxValue));
                break;
        }
    }

    /// <summary>
    /// Moitié du pas de quantification, en unités normalisées : un écart plus
    /// petit retomberait sur le même entier, autant ne pas réécrire l'octet.
    /// Zéro pour le flottant, où tout écart non nul compte.
    /// </summary>
    public static float HalfStep(WavFormat fmt) => fmt.BitsPerSample switch
    {
        8 => 0.5f / 128f,
        16 => 0.5f / 32768f,
        24 => 0.5f / 8388608f,
        32 when fmt.AudioFormat != 3 => 0.5f / 2147483648f,
        _ => 0f,
    };
}
