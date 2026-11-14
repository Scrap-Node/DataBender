using System.Buffers.Binary;
using System.Text;
using DataBender.Core;
using DataGlitchCore.Core;
using Xunit;

namespace DataBender.Core.Tests;

/// <summary>
/// Un test par bug confirmé à l'audit : chacun échouait avant son correctif.
/// </summary>
public class RegressionTests
{
    // ---- helpers ----

    private const ushort TagPcm = 1, TagFloat = 3, TagMuLaw = 7, TagExtensible = 0xFFFE;

    /// <summary>Corps de "fmt " : 16 octets, ou 40 en WAVE_FORMAT_EXTENSIBLE
    /// (cbSize 22 + bits valides + masque de canaux + GUID de sous-format).</summary>
    private static byte[] FmtBody(ushort tag, int channels, int rate, int bits, ushort subFormat = 0)
    {
        bool ext = tag == TagExtensible;
        var b = new byte[ext ? 40 : 16];
        BinaryPrimitives.WriteUInt16LittleEndian(b, tag);
        BinaryPrimitives.WriteInt16LittleEndian(b.AsSpan(2), (short)channels);
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(4), rate);
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(8), rate * channels * bits / 8);
        BinaryPrimitives.WriteInt16LittleEndian(b.AsSpan(12), (short)(channels * bits / 8));
        BinaryPrimitives.WriteInt16LittleEndian(b.AsSpan(14), (short)bits);
        if (ext)
        {
            BinaryPrimitives.WriteInt16LittleEndian(b.AsSpan(16), 22);
            BinaryPrimitives.WriteInt16LittleEndian(b.AsSpan(18), (short)bits);
            BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(20), channels == 2 ? 3 : 4);
            // KSDATAFORMAT_SUBTYPE_xxx = {0000xxxx-0000-0010-8000-00AA00389B71}
            BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(24), subFormat);
            new byte[] { 0x00, 0x00, 0x10, 0x00, 0x80, 0x00, 0x00, 0xAA, 0x00, 0x38, 0x9B, 0x71 }.CopyTo(b, 28);
        }
        return b;
    }

    /// <summary>WAV brut : tailles RIFF/data forçables (0xFFFFFFFF des flux), chunk
    /// optionnel après "data" (dans la racine) et octets collés après la racine.</summary>
    private static byte[] RawWav(byte[] fmtBody, byte[] data, uint? riffSize = null, uint? dataSize = null,
                                 byte[]? chunkAfterData = null, byte[]? afterRiff = null)
    {
        var ms = new MemoryStream();
        void Ascii(string s) => ms.Write(Encoding.ASCII.GetBytes(s));
        void U32(uint v) { Span<byte> t = stackalloc byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(t, v); ms.Write(t); }

        Ascii("RIFF"); U32(0); Ascii("WAVE");
        Ascii("fmt "); U32((uint)fmtBody.Length); ms.Write(fmtBody);
        Ascii("data"); U32(dataSize ?? (uint)data.Length); ms.Write(data);
        if (data.Length % 2 != 0) ms.WriteByte(0);
        if (chunkAfterData is not null) ms.Write(chunkAfterData);
        long riffEnd = ms.Length;
        if (afterRiff is not null) ms.Write(afterRiff);

        var bytes = ms.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4), riffSize ?? (uint)(riffEnd - 8));
        return bytes;
    }

    private static byte[] Chunk(string id, int size, byte fill = 0)
    {
        var c = new byte[8 + size + (size & 1)];
        Encoding.ASCII.GetBytes(id).CopyTo(c, 0);
        BinaryPrimitives.WriteInt32LittleEndian(c.AsSpan(4), size);
        c.AsSpan(8, size).Fill(fill);
        return c;
    }

    /// <summary>Signal mono → octets PCM 16 bits.</summary>
    private static byte[] Pcm16(float[] x)
    {
        var d = new byte[x.Length * 2];
        for (int i = 0; i < x.Length; i++)
            BinaryPrimitives.WriteInt16LittleEndian(d.AsSpan(2 * i), (short)Math.Round(x[i] * 32767));
        return d;
    }

    private static float[] Sine(int rate, int n, double hz, double amp)
    {
        var x = new float[n];
        for (int i = 0; i < n; i++) x[i] = (float)(amp * Math.Sin(2 * Math.PI * hz * i / rate));
        return x;
    }

    /// <summary>Fraction de fichier qui tombe pile sur l'octet <paramref name="offset"/>
    /// une fois multipliée par la longueur et tronquée (comme le moteur partagé).</summary>
    private static double At(int offset, int length) => (offset + 0.5) / length;

    // ---- 2. zone : espace du signal (poignées) vs espace du fichier (moteur) ----

    [Fact]
    public void Region_Lands_Where_The_Handles_Are_Even_With_A_Chunk_After_Data()
    {
        // 1 s de signal suivi d'un "id3 " aussi gros que lui (pochette) : avant
        // le correctif, 40-60 % du signal détruisait en fait 80-100 % de l'audio
        const int rate = 8000;
        var data = Pcm16(Sine(rate, rate, 440, 0.5));
        var wav = RawWav(FmtBody(TagPcm, 1, rate, 16), data, chunkAfterData: Chunk("id3 ", data.Length, 0x55));
        var buf = FileBuffer.FromBytes("t.wav", wav);
        var header = MediaProbe.Probe(buf.OriginalView);
        var w = header.Wav!;

        var opts = new DestructionOptions { Operator = DestructionOperator.Xor, Density = 1, BlockSize = 64, Seed = 1, ProtectHeader = true };
        (opts.RegionStart, opts.RegionEnd) = header.ToFileRegion(0.4, 0.6, buf.Length, opts.ProtectHeader);
        var batch = AudioDestruction.BuildBatch(buf, opts, new BandSelection(), header);

        int lo = w.DataOffset + (int)(0.4 * w.DataLength), hi = w.DataOffset + (int)(0.6 * w.DataLength);
        Assert.InRange(batch.FirstOffset, lo - 1, lo + 1);
        Assert.InRange(batch.LastOffset, hi - 1, hi + 1);
    }

    [Fact]
    public void Protected_Pass_Never_Touches_Chunks_After_Data()
    {
        const int rate = 8000;
        var data = Pcm16(Sine(rate, rate, 440, 0.5));
        var wav = RawWav(FmtBody(TagPcm, 1, rate, 16), data, chunkAfterData: Chunk("LIST", 4000, 0x55));
        var buf = FileBuffer.FromBytes("t.wav", wav);
        var header = MediaProbe.Probe(buf.OriginalView);
        var w = header.Wav!;

        // zone = tout le FICHIER, au cas où un appelant passerait des fractions brutes
        var opts = new DestructionOptions { Operator = DestructionOperator.Fixed, FixedValue = 0xAB, Density = 1, BlockSize = 64, Seed = 1, ProtectHeader = true };
        var batch = AudioDestruction.BuildBatch(buf, opts, new BandSelection(), header);

        Assert.NotEmpty(batch.Edits);
        Assert.All(batch.Edits, e =>
        {
            Assert.True(e.Offset >= w.DataOffset, $"en-tête touché à {e.Offset}");
            Assert.True(e.Offset + e.Length <= w.DataOffset + w.DataLength, $"chunk de queue touché à {e.Offset}");
        });
    }

    [Fact]
    public void Unprotected_Full_Region_Still_Reaches_The_Header()
    {
        // case décochée : comportement documenté conservé, en-tête destructible
        var data = Pcm16(Sine(8000, 800, 440, 0.5));
        var buf = FileBuffer.FromBytes("t.wav", RawWav(FmtBody(TagPcm, 1, 8000, 16), data));
        var header = MediaProbe.Probe(buf.OriginalView);

        var opts = new DestructionOptions { Operator = DestructionOperator.Fixed, FixedValue = 0xAB, Density = 1, BlockSize = 16, Seed = 1, ProtectHeader = false };
        (opts.RegionStart, opts.RegionEnd) = header.ToFileRegion(0, 1, buf.Length, opts.ProtectHeader);
        var batch = AudioDestruction.BuildBatch(buf, opts, new BandSelection(), header);

        Assert.Equal(0, batch.FirstOffset);
        Assert.Equal(buf.Length, batch.LastOffset);
    }

    // ---- 4. bande : la queue du filtre doit être écrite, pas coupée ----

    [Fact]
    public void Band_Confined_Block_Does_Not_Leak_Outside_The_Band()
    {
        // un seul bloc détruit sur un 440 Hz, bande 4-8 kHz : avant le correctif
        // la dégradation filtrée était coupée net aux bords du bloc → 37 %
        // de son énergie hors bande (clic large bande)
        const int rate = 44100;
        var x = Sine(rate, rate * 2, 440, 0.5);
        var wav = RawWav(FmtBody(TagPcm, 1, rate, 16), Pcm16(x));
        var buf = FileBuffer.FromBytes("t.wav", wav);
        var header = MediaProbe.Probe(buf.OriginalView);
        var w = header.Wav!;

        int block = 256, at = w.DataOffset + w.DataLength / 2;
        var opts = new DestructionOptions
        {
            Operator = DestructionOperator.Zero, Density = 1, BlockSize = block, Seed = 3,
            RegionStart = At(at, buf.Length), RegionEnd = At(at + block, buf.Length),
        };
        var batch = AudioDestruction.BuildBatch(buf, opts, new BandSelection { LowHz = 4000, HighHz = 8000 }, header);
        new OperationJournal(buf).Apply(batch);

        int n = 1 << 17;
        var re = new float[n];
        var im = new float[n];
        var current = buf.CurrentView.ReadAll();
        var original = buf.OriginalView.ReadAll();
        for (int i = 0; i < x.Length; i++)
        {
            int off = w.DataOffset + 2 * i;
            re[i] = (BinaryPrimitives.ReadInt16LittleEndian(current.AsSpan(off, 2))
                   - BinaryPrimitives.ReadInt16LittleEndian(original.AsSpan(off, 2))) / 32768f;
        }
        Fft.Transform(re, im, inverse: false);
        double inBand = 0, outBand = 0, binHz = (double)rate / n;
        for (int k = 1; k < n / 2; k++)
        {
            double e = re[k] * re[k] + im[k] * im[k], f = k * binHz;
            if (f >= 4000 && f <= 8000) inBand += e; else outBand += e;
        }
        double leak = outBand / (inBand + outBand);
        Assert.True(leak < 0.05, $"{leak:P1} de la dégradation hors de la bande visée");
    }

    // ---- 5. bande : ne pas réécrire les échantillons que la passe n'a pas touchés ----

    [Fact]
    public void Band_Confined_Pass_Only_Changes_Samples_Near_Destroyed_Blocks()
    {
        // fort niveau (|s| > 16384) : là où l'aller-retour 32768 / 32767
        // décalait chaque échantillon d'un LSB sur toute l'étendue de la passe
        const int rate = 44100;
        var wav = RawWav(FmtBody(TagPcm, 1, rate, 16), Pcm16(Sine(rate, rate * 4, 440, 0.9)));
        var buf = FileBuffer.FromBytes("t.wav", wav);
        var header = MediaProbe.Probe(buf.OriginalView);
        var w = header.Wav!;

        var opts = new DestructionOptions { Operator = DestructionOperator.Zero, Density = 0.004, BlockSize = 128, Seed = 7, RegionStart = 0.1, RegionEnd = 0.9 };
        var raw = DestructionEngine.BuildBatch(buf, opts, header.ToMask(opts.ProtectHeader));
        Assert.True(raw.EditCount >= 2, "il faut au moins deux blocs éloignés pour ouvrir une étendue");

        new OperationJournal(buf).Apply(AudioDestruction.BuildBatch(buf, opts, new BandSelection { LowHz = 1000, HighHz = 4000 }, header));

        // la dégradation filtrée s'étale au plus d'une fenêtre FFT autour de chaque bloc
        int reach = BandFilter.FftSize * 2;
        int far = 0;
        var before = buf.OriginalView.ReadAll();
        var after = buf.CurrentView.ReadAll();
        for (int off = w.DataOffset; off + 2 <= w.DataOffset + w.DataLength; off += 2)
        {
            if (before.AsSpan(off, 2).SequenceEqual(after.AsSpan(off, 2))) continue;
            if (!raw.Edits.Any(e => off >= e.Offset - reach && off < e.Offset + e.Length + reach)) far++;
        }
        Assert.Equal(0, far);
    }

    [Theory]
    [InlineData(16, 20000)]
    [InlineData(16, 32767)]
    [InlineData(16, -32768)]
    [InlineData(24, 5000000)]
    [InlineData(24, -8388608)]
    public void PcmCodec_Write_Is_The_Exact_Inverse_Of_Read(int bits, int sample)
    {
        var fmt = new WavFormat(44100, 1, bits, 1, 0, 0);
        var b = new byte[4];
        for (int i = 0; i < bits / 8; i++) b[i] = (byte)(sample >> (8 * i));
        var original = b.ToArray();

        PcmCodec.Write(b, fmt, PcmCodec.Read(b, fmt));

        Assert.Equal(original, b);
    }

    // ---- 6. format : seul le PCM entier ou flottant est lu, EXTENSIBLE compris ----

    [Fact]
    public void Probe_Reads_Extensible_Float_As_Float()
    {
        var data = new byte[8 * 100];
        for (int i = 0; i < 200; i++) BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(4 * i), 0.0125f);
        var wav = RawWav(FmtBody(TagExtensible, 2, 96000, 32, subFormat: TagFloat), data);

        var info = MediaProbe.Probe(wav.View());

        Assert.NotNull(info.Wav);
        Assert.Equal(0.0125f, Waveform.Extract(wav.View(), info.Wav!, 4).Max.Max(), precision: 4);
    }

    [Fact]
    public void Probe_Accepts_Extensible_Integer_Pcm()
    {
        var data = new byte[3 * 100];
        var wav = RawWav(FmtBody(TagExtensible, 1, 48000, 24, subFormat: TagPcm), data);
        var info = MediaProbe.Probe(wav.View());
        Assert.NotNull(info.Wav);
        Assert.Equal(24, info.Wav!.BitsPerSample);
    }

    [Theory]
    [InlineData(TagMuLaw, 8, (ushort)0)]
    [InlineData(TagExtensible, 8, TagMuLaw)]
    [InlineData(TagFloat, 16, (ushort)0)]   // flottant 16 bits : n'existe pas
    public void Probe_Rejects_Non_Pcm_Encodings(ushort tag, int bits, ushort subFormat)
    {
        var wav = RawWav(FmtBody(tag, 1, 8000, bits, subFormat), new byte[200]);
        Assert.Null(MediaProbe.Probe(wav.View()).Wav);
    }

    // ---- 8 / c. parcours RIFF : la racine ne dicte plus rien, on s'arrête à "data" ----

    [Fact]
    public void Probe_Ignores_Junk_After_The_Riff_Chunk()
    {
        // tag ID3v1 collé après la racine, titre en Latin-1 : son 8e octet
        // (0xE9) donnait une "taille" > 2 Go et faisait rejeter tout le fichier
        var tag = new byte[128];
        Encoding.ASCII.GetBytes("TAG").CopyTo(tag, 0);
        Encoding.Latin1.GetBytes("Ma vé en rose").CopyTo(tag, 3);
        var data = Pcm16(Sine(8000, 800, 440, 0.5));

        var info = MediaProbe.Probe(RawWav(FmtBody(TagPcm, 1, 8000, 16), data, afterRiff: tag).View());

        Assert.NotNull(info.Wav);
        Assert.Equal(data.Length, info.Wav!.DataLength);
    }

    [Theory]
    [InlineData(0u)]
    [InlineData(1000u)]
    [InlineData(0xFFFFFFFFu)]
    public void Probe_Ignores_A_Wrong_Riff_Size(uint riffSize)
    {
        var data = Pcm16(Sine(8000, 4000, 440, 0.5));
        var info = MediaProbe.Probe(RawWav(FmtBody(TagPcm, 1, 8000, 16), data, riffSize: riffSize).View());
        Assert.NotNull(info.Wav);
        Assert.Equal(data.Length, info.Wav!.DataLength);
    }

    [Fact]
    public void Probe_Reads_A_Streamed_Wav_Up_To_The_End_Of_The_Buffer()
    {
        // sortie d'un ffmpeg en pipe : tailles RIFF et data inconnues (0xFFFFFFFF)
        var data = Pcm16(Sine(8000, 4000, 440, 0.5));
        var wav = RawWav(FmtBody(TagPcm, 1, 8000, 16), data, riffSize: 0xFFFFFFFF, dataSize: 0xFFFFFFFF);

        var info = MediaProbe.Probe(wav.View());

        Assert.NotNull(info.Wav);
        Assert.Equal(wav.Length - info.Wav!.DataOffset, info.Wav.DataLength);
    }
}
