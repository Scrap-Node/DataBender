using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace DataBender.Core;

/// <summary>
/// Les frames PCM d'une fenêtre, ramenées à un échantillon par frame (la
/// moyenne des canaux), pour l'enveloppe et le spectrogramme. Mêmes calculs
/// que <see cref="PcmCodec.Read"/> appelé frame par frame, au bit près ; le
/// format n'est simplement plus retesté à chaque échantillon.
/// </summary>
internal static class PcmFrames
{
    /// <summary>
    /// Étend <paramref name="lo"/> et <paramref name="hi"/> aux valeurs des
    /// <paramref name="count"/> frames de <paramref name="data"/>. Comme
    /// l'enveloppe d'avant, un NaN ne compte pas.
    /// </summary>
    public static void MinMax(ReadOnlySpan<byte> data, int count, WavFormat fmt, ref float lo, ref float hi)
    {
        int channels = Math.Max(1, fmt.Channels);
        switch (fmt.BitsPerSample)
        {
            case 16 when channels <= 2 && BitConverter.IsLittleEndian:
                MinMax16(MemoryMarshal.Cast<byte, short>(data[..(count * 2 * channels)]), channels, ref lo, ref hi);
                break;
            case 8:
                MinMax<U8>(data, count, channels, ref lo, ref hi);
                break;
            case 16:
                MinMax<S16>(data, count, channels, ref lo, ref hi);
                break;
            case 24:
                MinMax<S24>(data, count, channels, ref lo, ref hi);
                break;
            case 32 when fmt.AudioFormat == 3:
                MinMax<F32>(data, count, channels, ref lo, ref hi);
                break;
            case 32:
                MinMax<S32>(data, count, channels, ref lo, ref hi);
                break;
            default:
                // format que MediaProbe refuse : PcmCodec y lit 0
                MinMax<Silent>(data, count, channels, ref lo, ref hi);
                break;
        }
    }

    /// <summary>La moyenne des canaux de chaque frame, dans <paramref name="destination"/>.</summary>
    public static void Mix(ReadOnlySpan<byte> data, WavFormat fmt, Span<float> destination)
    {
        int channels = Math.Max(1, fmt.Channels);
        switch (fmt.BitsPerSample)
        {
            case 8: Mix<U8>(data, channels, destination); break;
            case 16: Mix<S16>(data, channels, destination); break;
            case 24: Mix<S24>(data, channels, destination); break;
            case 32 when fmt.AudioFormat == 3: Mix<F32>(data, channels, destination); break;
            case 32: Mix<S32>(data, channels, destination); break;
            default: Mix<Silent>(data, channels, destination); break;
        }
    }

    private static void MinMax<T>(ReadOnlySpan<byte> data, int count, int channels, ref float lo, ref float hi)
        where T : struct, ISample
    {
        int frameSize = T.Bytes * channels;
        float l = lo, h = hi;
        for (int k = 0; k < count; k++)
        {
            int off = k * frameSize;
            float sum = 0f;
            for (int c = 0; c < channels; c++) sum += T.Read(data, off + c * T.Bytes);
            float v = sum / channels;
            if (v < l) l = v;
            if (v > h) h = v;
        }
        lo = l;
        hi = h;
    }

    private static void Mix<T>(ReadOnlySpan<byte> data, int channels, Span<float> destination)
        where T : struct, ISample
    {
        int frameSize = T.Bytes * channels;
        for (int k = 0; k < destination.Length; k++)
        {
            int off = k * frameSize;
            float sum = 0f;
            for (int c = 0; c < channels; c++) sum += T.Read(data, off + c * T.Bytes);
            destination[k] = sum / channels;
        }
    }

    /// <summary>
    /// 16 bits, mono ou stéréo : la moyenne des canaux se calcule exactement en
    /// entier. En mono, x / 32768 ; en stéréo, (a / 32768 + b / 32768) / 2 vaut
    /// exactement (a + b) / 65536, a + b tenant sur 17 bits. Ces divisions par
    /// une puissance de deux sont exactes et croissantes : le min et le max des
    /// entiers, une fois divisés, sont ceux des flottants, au bit près.
    /// </summary>
    private static void MinMax16(ReadOnlySpan<short> s, int channels, ref float lo, ref float hi)
    {
        if (s.IsEmpty) return;
        int min = int.MaxValue, max = int.MinValue;
        float scale;
        if (channels == 1)
        {
            scale = 32768f;
            int i = 0;
            if (Vector128.IsHardwareAccelerated && s.Length >= Vector128<short>.Count)
            {
                ref short r = ref MemoryMarshal.GetReference(s);
                var vmin = Vector128.Create(short.MaxValue);
                var vmax = Vector128.Create(short.MinValue);
                for (int last = s.Length - Vector128<short>.Count; i <= last; i += Vector128<short>.Count)
                {
                    var v = Vector128.LoadUnsafe(ref r, (nuint)i);
                    vmin = Vector128.Min(vmin, v);
                    vmax = Vector128.Max(vmax, v);
                }
                for (int k = 0; k < Vector128<short>.Count; k++)
                {
                    min = Math.Min(min, vmin.GetElement(k));
                    max = Math.Max(max, vmax.GetElement(k));
                }
            }
            for (; i < s.Length; i++)
            {
                int v = s[i];
                if (v < min) min = v;
                if (v > max) max = v;
            }
        }
        else
        {
            scale = 65536f;
            for (int i = 0; i + 1 < s.Length; i += 2)
            {
                int v = s[i] + s[i + 1];
                if (v < min) min = v;
                if (v > max) max = v;
            }
        }
        float l = min / scale, h = max / scale;
        if (l < lo) lo = l;
        if (h > hi) hi = h;
    }

    /// <summary>Un échantillon d'un format, lu comme <see cref="PcmCodec.Read"/> le lit.</summary>
    private interface ISample
    {
        static abstract int Bytes { get; }

        static abstract float Read(ReadOnlySpan<byte> data, int offset);
    }

    private readonly struct U8 : ISample
    {
        public static int Bytes => 1;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float Read(ReadOnlySpan<byte> data, int offset) => (data[offset] - 128) / 128f;
    }

    private readonly struct S16 : ISample
    {
        public static int Bytes => 2;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float Read(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadInt16LittleEndian(data[offset..]) / 32768f;
    }

    private readonly struct S24 : ISample
    {
        public static int Bytes => 3;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float Read(ReadOnlySpan<byte> data, int offset)
        {
            int v = data[offset] | (data[offset + 1] << 8) | (data[offset + 2] << 16);
            if ((v & 0x800000) != 0) v |= unchecked((int)0xFF000000);
            return v / 8388608f;
        }
    }

    private readonly struct S32 : ISample
    {
        public static int Bytes => 4;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float Read(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadInt32LittleEndian(data[offset..]) / 2147483648f;
    }

    private readonly struct F32 : ISample
    {
        public static int Bytes => 4;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float Read(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadSingleLittleEndian(data[offset..]);
    }

    /// <summary>Un format que <see cref="PcmCodec.Read"/> ne sait pas lire : il rend 0.</summary>
    private readonly struct Silent : ISample
    {
        public static int Bytes => 1;

        public static float Read(ReadOnlySpan<byte> data, int offset) => 0f;
    }
}
