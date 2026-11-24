using System.Buffers.Binary;
using System.Text;
using DataBender.Core.Tests.Reference;
using DataGlitchCore.Core;
using Xunit;

namespace DataBender.Core.Tests;

/// <summary>
/// La vue lue d'un seul passage rend, au bit près, ce que rendaient les calculs
/// séparés d'avant : l'enveloppe des deux états (ReferenceWaveform), la diff
/// d'octets (DiffMap sur les spans) et le spectrogramme du courant
/// (ReferenceSpectrogram). Sur tous les formats, en mono et en multicanal,
/// avant et après destruction, sur des fenêtres larges, étroites, en bout de
/// fichier, et assez étroites pour que les colonnes se chevauchent (repli
/// sur les calculs séparés).
/// </summary>
public sealed class ViewRenderTests
{
    private const int Buckets = 1600, Columns = 480, Rows = 128;

    public static TheoryData<ushort, int, int> Formats()
    {
        var data = new TheoryData<ushort, int, int>();
        foreach (var (tag, bits) in new (ushort, int)[] { (1, 8), (1, 16), (1, 24), (1, 32), (3, 32) })
            foreach (int channels in new[] { 1, 2, 6 })
                data.Add(tag, bits, channels);
        return data;
    }

    private static readonly ViewWindow[] Views =
    [
        ViewWindow.Full,
        new(0.3, 0.31),
        new(0.42, 0.47),     // à cheval sur la zone détruite
        new(0.9, 1),         // en bout de fichier
        new(0.5, 0.5001),    // moins de frames que de colonnes : repli
        new(0, 0.0001),
    ];

    [Theory]
    [MemberData(nameof(Formats))]
    public void Renders_The_Same_As_The_Separate_Readers(ushort tag, int bits, int channels)
    {
        var wav = Build(tag, bits, channels, frames: 300_000);
        var buffer = FileBuffer.FromBytes("essai.wav", (byte[])wav.Clone());
        var journal = new OperationJournal(buffer);
        var header = MediaProbe.Probe(buffer.Original);
        var fmt = header.Wav!;
        var cache = new EnvelopeCache();

        // rien de détruit : l'original suffit
        CheckAll(buffer, journal, fmt, wav, cache, "intact");

        // une zone détruite : les fenêtres hors zone n'ont rien changé, les autres si
        Destroy(buffer, journal, header, 0.4, 0.45, seed: 1);
        CheckAll(buffer, journal, fmt, wav, cache, "zone");

        // tout le signal, flottants aberrants compris
        Destroy(buffer, journal, header, 0, 1, seed: 2);
        CheckAll(buffer, journal, fmt, wav, cache, "tout");
    }

    [Fact]
    public void A_Cancelled_View_Stops()
    {
        var wav = Build(1, 16, 2, frames: 300_000);
        var buffer = FileBuffer.FromBytes("essai.wav", wav);
        var journal = new OperationJournal(buffer);
        var header = MediaProbe.Probe(buffer.Original);
        Destroy(buffer, journal, header, 0, 1, seed: 3);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        Assert.Throws<OperationCanceledException>(() =>
            ViewRender.Render(buffer, journal, header.Wav!, ViewWindow.Full, Buckets, Columns, Rows, ct: cancelled.Token));
        Assert.Throws<OperationCanceledException>(() => Waveform.Extract(buffer.Current, header.Wav!, Buckets, ViewWindow.Full, cancelled.Token));
        Assert.Throws<OperationCanceledException>(() => Spectrogram.Compute(buffer.Current, header.Wav!, Columns, Rows, ViewWindow.Full, cancelled.Token));
    }

    [Fact]
    public void The_Cache_Keeps_Only_The_Most_Recent_Windows()
    {
        var cache = new EnvelopeCache();
        var data = WaveformData.Empty(4);
        static ViewWindow Window(int i) => new(i / 100.0, i / 100.0 + 0.01);
        for (int i = 0; i < EnvelopeCache.Capacity + 5; i++) cache.Add(Window(i), 4, data);

        Assert.Equal(EnvelopeCache.Capacity, cache.Count);
        Assert.False(cache.TryGet(Window(0), 4, out _));       // la plus ancienne est partie
        Assert.True(cache.TryGet(Window(20), 4, out _));
        Assert.False(cache.TryGet(Window(20), 8, out _));      // autre nombre de colonnes
        cache.Clear();
        Assert.Equal(0, cache.Count);
    }

    private static void CheckAll(FileBuffer buffer, OperationJournal journal, WavFormat fmt, byte[] original, EnvelopeCache cache, string state)
    {
        var current = buffer.Current.ReadAll();
        foreach (var view in Views)
        {
            // deux fois : la seconde prend l'enveloppe de l'original dans le cache
            for (int pass = 0; pass < 2; pass++)
            {
                var r = ViewRender.Render(buffer, journal, fmt, view, Buckets, Columns, Rows, cache);
                string where = $"{state}, fenêtre [{view.Start}, {view.End}], rendu {pass + 1}";
                AssertSame(ReferenceWaveform.Extract(original, fmt, Buckets, view), r.Original, "original, " + where);
                AssertSame(ReferenceWaveform.Extract(current, fmt, Buckets, view), r.Current, "courant, " + where);
                long from = fmt.DataOffset + (long)(view.Start * fmt.DataLength);
                long length = Math.Max(1, (long)(view.Span * fmt.DataLength));
                Assert.True(DiffMap.Compute(original, current, Buckets, (int)from, (int)length).AsSpan().SequenceEqual(r.Diff), "diff, " + where);
                Assert.True(ReferenceSpectrogram.Compute(current, fmt, Columns, Rows, view).Cells.AsSpan().SequenceEqual(r.Spectro.Cells), "spectrogramme, " + where);
            }
        }
    }

    private static void AssertSame(WaveformData expected, WaveformData actual, string where)
    {
        Assert.True(expected.Min.AsSpan().SequenceEqual(actual.Min), "min " + where);
        Assert.True(expected.Max.AsSpan().SequenceEqual(actual.Max), "max " + where);
    }

    private static void Destroy(FileBuffer buffer, OperationJournal journal, WavHeader header, double from, double to, int seed)
    {
        var options = new DestructionOptions
        {
            Operator = DestructionOperator.Xor, Density = 0.15, BlockSize = 61, Seed = seed, ProtectHeader = true, XorMask = 0x5A,
        };
        (options.RegionStart, options.RegionEnd) = header.ToFileRegion(from, to, buffer.Length, true);
        journal.Apply(DestructionEngine.BuildBatch(buffer, options, header.ToMask(true)));
    }

    /// <summary>Un WAV de sinus et de bruit, dans le format demandé ; un chunk LIST avant "data", comme ceux de ffmpeg.</summary>
    internal static byte[] Build(ushort tag, int bits, int channels, int frames)
    {
        int bytesPerSample = bits / 8, frameSize = bytesPerSample * channels;
        var data = new byte[frames * frameSize];
        var rng = new Random(bits * 10 + channels);
        for (int f = 0; f < frames; f++)
        {
            for (int c = 0; c < channels; c++)
            {
                double v = 0.6 * Math.Sin(f * (0.01 + 0.003 * c)) + 0.2 * (rng.NextDouble() - 0.5);
                var s = data.AsSpan(f * frameSize + c * bytesPerSample, bytesPerSample);
                switch (bits)
                {
                    case 8: s[0] = (byte)Math.Clamp(128 + v * 127, 0, 255); break;
                    case 16: BinaryPrimitives.WriteInt16LittleEndian(s, (short)(v * 32767)); break;
                    case 24:
                        int i24 = (int)(v * 8388607);
                        s[0] = (byte)i24; s[1] = (byte)(i24 >> 8); s[2] = (byte)(i24 >> 16);
                        break;
                    case 32 when tag == 3: BinaryPrimitives.WriteSingleLittleEndian(s, (float)v); break;
                    default: BinaryPrimitives.WriteInt32LittleEndian(s, (int)(v * int.MaxValue)); break;
                }
            }
        }

        var ms = new MemoryStream();
        void U32(uint v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(b, v); ms.Write(b); }
        void U16(ushort v) { Span<byte> b = stackalloc byte[2]; BinaryPrimitives.WriteUInt16LittleEndian(b, v); ms.Write(b); }
        ms.Write("RIFF"u8); U32(0); ms.Write("WAVE"u8);
        ms.Write("fmt "u8); U32(16); U16(tag); U16((ushort)channels); U32(48000); U32((uint)(48000 * frameSize)); U16((ushort)frameSize); U16((ushort)bits);
        ms.Write("LIST"u8); U32(10); ms.Write(Encoding.ASCII.GetBytes("INFOISFT\0\0"));
        ms.Write("data"u8); U32((uint)data.Length); ms.Write(data);
        var bytes = ms.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4), (uint)(bytes.Length - 8));
        return bytes;
    }
}
