using System.Buffers.Binary;
using System.Text;
using DataBender.Core;
using DataGlitchCore.Core;
using Xunit;

namespace DataBender.Core.Tests;

public class WavExportTests
{
    // ---------- brut ----------

    [Fact]
    public async Task Raw_IsTheCurrentBufferByteForByte()
    {
        var buffer = Load(Wav(Fmt(1, 1, 8000, 16), Pcm16(400)));
        Destroy(buffer, 0, "XXXX"u8.ToArray()); // même l'en-tête

        var bytes = await ExportAsync(buffer, WavExportKind.Raw);

        Assert.Equal(buffer.Current.ReadAll(), bytes);
    }

    // ---------- réparé ----------

    [Fact]
    public async Task Repaired_IsTheRawFileWhenNothingNeedsRepair()
    {
        var buffer = Load(Wav(Fmt(1, 2, 8000, 16), Pcm16(400)));
        Destroy(buffer, 44 + 10, [1, 2, 3, 4]);

        Assert.Equal(await ExportAsync(buffer, WavExportKind.Raw), await ExportAsync(buffer, WavExportKind.Repaired));
    }

    [Fact]
    public async Task Repaired_RestoresADestroyedHeader_AndKeepsTheDestroyedSamples()
    {
        var wav = Wav(Fmt(1, 1, 8000, 16), Pcm16(400));
        var buffer = Load(wav);
        Destroy(buffer, 0, new byte[44]);            // en-tête mis à zéro
        Destroy(buffer, 44 + 100, [9, 9, 9, 9]);     // et des échantillons

        var bytes = await ExportAsync(buffer, WavExportKind.Repaired);

        Assert.Equal(wav.AsSpan(0, 44).ToArray(), bytes.AsSpan(0, 44).ToArray());
        Assert.Equal(buffer.Current.ReadAll()[44..], bytes.AsSpan(44).ToArray());
        Assert.NotNull(MediaProbe.Probe(bytes.View()).Wav);
    }

    [Fact]
    public async Task Repaired_FixesTheSizesOfAFileCutAtTheCap()
    {
        // 16 bits stéréo : 4 octets par frame. Coupé à 44 + 1001 octets, en pleine frame.
        var wav = Wav(Fmt(1, 2, 8000, 16), Pcm16(2000));
        // la copie de l'upload, coupée au cap
        var buffer = FileBuffer.FromBytes("essai.wav", wav[..(44 + 1001)]);

        var bytes = await ExportAsync(buffer, WavExportKind.Repaired);

        Assert.Equal(44 + 1000, bytes.Length);
        Assert.Equal((uint)(bytes.Length - 8), BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(4)));
        Assert.Equal(1000u, BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(40)));
        Assert.Equal(wav.AsSpan(44, 1000).ToArray(), bytes.AsSpan(44).ToArray());
    }

    [Fact]
    public async Task Repaired_FixesTheSizesOfAStreamedWav()
    {
        // WAV de flux : RIFF et data annoncent 0xFFFFFFFF faute de connaître leur taille
        var buffer = Load(Wav(Fmt(1, 1, 8000, 16), Pcm16(100), riffSize: uint.MaxValue, dataSize: uint.MaxValue));

        var bytes = await ExportAsync(buffer, WavExportKind.Repaired);

        Assert.Equal((uint)(bytes.Length - 8), BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(4)));
        Assert.Equal(200u, BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(40)));
    }

    [Fact]
    public async Task Repaired_TamesFloatsThatWouldBlowUpAPlayer()
    {
        float[] samples = [float.NaN, float.PositiveInfinity, float.NegativeInfinity, 2.5f, -3f, 0.5f, -0.25f, -0f];
        var buffer = Load(Wav(Fmt(3, 1, 8000, 32), Float32(samples)));

        var bytes = await ExportAsync(buffer, WavExportKind.Repaired);

        Assert.Equal([0f, 0f, 0f, 1f, -1f, 0.5f, -0.25f, -0f], ReadFloats(bytes.AsSpan(44)));
        // le brut, lui, garde tout
        Assert.True(float.IsNaN(ReadFloats((await ExportAsync(buffer, WavExportKind.Raw)).AsSpan(44))[0]));
    }

    [Fact]
    public async Task Repaired_FixesTheFactChunkOfAFloatCutAtTheCap()
    {
        // flottant stéréo, 1000 frames annoncées par "fact", comme l'écrit ffmpeg ; coupé au cap après 300
        var data = Float32(Enumerable.Range(0, 2000).Select(i => MathF.Sin(i * 0.1f) * 0.5f).ToArray());
        var wav = Wav(Fmt(3, 2, 48000, 32), data, beforeData: Chunk("fact", U32(1000)));
        int dataOffset = (int)MediaProbe.Probe(wav.View()).Wav!.DataOffset;
        var buffer = FileBuffer.FromBytes("essai.wav", wav[..(dataOffset + 300 * 8 + 5)]);

        var bytes = await ExportAsync(buffer, WavExportKind.Repaired);

        Assert.Equal(300u, Fact(bytes));
        Assert.Equal(dataOffset + 300 * 8, bytes.Length);
        // entier, il annonce déjà le bon compte : le réparé reste le brut
        var whole = Load(wav);
        Assert.Equal(1000u, Fact(await ExportAsync(whole, WavExportKind.Repaired)));
        Assert.Equal(await ExportAsync(whole, WavExportKind.Raw), await ExportAsync(whole, WavExportKind.Repaired));
    }

    [Fact]
    public async Task Repaired_TamesFloatsAcrossChunkBoundaries()
    {
        // plus d'un morceau d'écriture (1 Mo) : chaque échantillon doit être vu
        int count = 300_000;
        var samples = Enumerable.Range(0, count).Select(i => i % 3 == 0 ? float.NaN : 4f).ToArray();
        var buffer = Load(Wav(Fmt(3, 1, 48000, 32), Float32(samples)));

        var bytes = await ExportAsync(buffer, WavExportKind.Repaired);

        var output = ReadFloats(bytes.AsSpan(44));
        Assert.Equal(count, output.Length);
        Assert.All(output, v => Assert.True(v is 0f or 1f));
    }

    [Fact]
    public async Task Repaired_KeepsWellFormedTrailingChunks_AndDropsGarbageAfterThem()
    {
        var list = Chunk("LIST", 13, fill: (byte)'a'); // taille impaire : octet d'alignement
        var id3v1 = Encoding.ASCII.GetBytes("TAG" + new string('x', 125));
        var wav = Wav(Fmt(1, 1, 8000, 16), Pcm16(50), chunkAfterData: list, afterRiff: id3v1);
        var buffer = Load(wav);

        var bytes = await ExportAsync(buffer, WavExportKind.Repaired);

        Assert.Equal(44 + 100 + list.Length, bytes.Length);
        Assert.Equal(list, bytes.AsSpan(144).ToArray());
        Assert.Equal((uint)(bytes.Length - 8), BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(4)));
    }

    [Fact]
    public async Task Repaired_TakesTrailingChunksFromTheOriginal()
    {
        // en-tête non protégé : une passe a pu détruire les chunks de queue
        var list = Chunk("LIST", 12, fill: (byte)'a');
        var buffer = Load(Wav(Fmt(1, 1, 8000, 16), Pcm16(50), chunkAfterData: list));
        Destroy(buffer, 144, new byte[8]);

        var bytes = await ExportAsync(buffer, WavExportKind.Repaired);

        Assert.Equal(list, bytes.AsSpan(144).ToArray());
    }

    [Fact]
    public async Task Repaired_PadsAnOddDataChunk()
    {
        // 8 bits mono, 101 échantillons : le chunk data est impair
        var buffer = Load(Wav(Fmt(1, 1, 8000, 8), Enumerable.Repeat((byte)128, 101).ToArray()));

        var bytes = await ExportAsync(buffer, WavExportKind.Repaired);

        Assert.Equal(44 + 101 + 1, bytes.Length);
        Assert.Equal(101u, BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(40)));
        Assert.Equal((uint)(bytes.Length - 8), BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(4)));
    }

    // ---------- nom ----------

    [Theory]
    [InlineData("boucle.wav", WavExportKind.Repaired, "boucle_databent.wav")]
    [InlineData("boucle.wav", WavExportKind.Raw, "boucle_databent_brut.wav")]
    [InlineData("été 2026.WAV", WavExportKind.Repaired, "été 2026_databent.wav")]
    [InlineData(".wav", WavExportKind.Repaired, "sans-titre_databent.wav")]
    public void FileName_SaysWhatTheExportIs(string source, WavExportKind kind, string expected) =>
        Assert.Equal(expected, WavExport.FileName(source, kind));

    // ---------- outils ----------

    /// <summary>Exporte, et vérifie au passage que la taille annoncée est la taille écrite.</summary>
    private static async Task<byte[]> ExportAsync(FileBuffer buffer, WavExportKind kind)
    {
        var wav = MediaProbe.Probe(buffer.Original).Wav!;
        using var output = new MemoryStream();
        await WavExport.WriteAsync(buffer, wav, kind, output);
        Assert.Equal(WavExport.Length(buffer, wav, kind), output.Length);
        return output.ToArray();
    }

    private static FileBuffer Load(byte[] wav) => FileBuffer.FromBytes("essai.wav", wav);

    /// <summary>Écrit dans l'état courant, comme le ferait une passe.</summary>
    private static void Destroy(FileBuffer buffer, int offset, byte[] bytes)
    {
        buffer.Write(offset, bytes);
    }

    private static byte[] Fmt(ushort tag, int channels, int rate, int bits)
    {
        var b = new byte[16];
        BinaryPrimitives.WriteUInt16LittleEndian(b, tag);
        BinaryPrimitives.WriteInt16LittleEndian(b.AsSpan(2), (short)channels);
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(4), rate);
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(8), rate * channels * bits / 8);
        BinaryPrimitives.WriteInt16LittleEndian(b.AsSpan(12), (short)(channels * bits / 8));
        BinaryPrimitives.WriteInt16LittleEndian(b.AsSpan(14), (short)bits);
        return b;
    }

    /// <summary>WAV à en-tête de 44 octets ; tailles forçables, chunk avant ou après "data", octets après la racine.</summary>
    private static byte[] Wav(byte[] fmt, byte[] data, uint? riffSize = null, uint? dataSize = null,
                              byte[]? chunkAfterData = null, byte[]? afterRiff = null, byte[]? beforeData = null)
    {
        var ms = new MemoryStream();
        ms.Write("RIFF"u8); ms.Write(new byte[4]); ms.Write("WAVEfmt "u8);
        ms.Write(U32((uint)fmt.Length)); ms.Write(fmt);
        if (beforeData is not null) ms.Write(beforeData);
        ms.Write("data"u8); ms.Write(U32(dataSize ?? (uint)data.Length)); ms.Write(data);
        if (data.Length % 2 != 0) ms.WriteByte(0);
        if (chunkAfterData is not null) ms.Write(chunkAfterData);
        long riffEnd = ms.Length;
        if (afterRiff is not null) ms.Write(afterRiff);

        var bytes = ms.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4), riffSize ?? (uint)(riffEnd - 8));
        return bytes;
    }

    private static byte[] U32(uint v)
    {
        var b = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(b, v);
        return b;
    }

    /// <summary>Le nombre de frames du chunk "fact".</summary>
    private static uint Fact(byte[] wav)
    {
        for (int pos = 12; pos + 12 <= wav.Length;)
        {
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(wav.AsSpan(pos + 4));
            if (wav.AsSpan(pos, 4).SequenceEqual("fact"u8)) return BinaryPrimitives.ReadUInt32LittleEndian(wav.AsSpan(pos + 8));
            pos += 8 + (int)size + (int)(size & 1);
        }
        throw new InvalidOperationException("pas de chunk fact");
    }

    private static byte[] Chunk(string id, byte[] content)
    {
        var c = new byte[8 + content.Length + (content.Length & 1)];
        Encoding.ASCII.GetBytes(id).CopyTo(c, 0);
        BinaryPrimitives.WriteInt32LittleEndian(c.AsSpan(4), content.Length);
        content.CopyTo(c, 8);
        return c;
    }

    private static byte[] Chunk(string id, int size, byte fill)
    {
        var c = new byte[8 + size + (size & 1)];
        Encoding.ASCII.GetBytes(id).CopyTo(c, 0);
        BinaryPrimitives.WriteInt32LittleEndian(c.AsSpan(4), size);
        c.AsSpan(8, size).Fill(fill);
        return c;
    }

    private static byte[] Pcm16(int samples)
    {
        var d = new byte[samples * 2];
        for (int i = 0; i < samples; i++)
            BinaryPrimitives.WriteInt16LittleEndian(d.AsSpan(2 * i), (short)(Math.Sin(i * 0.3) * 12000));
        return d;
    }

    private static byte[] Float32(float[] samples)
    {
        var d = new byte[samples.Length * 4];
        for (int i = 0; i < samples.Length; i++)
            BinaryPrimitives.WriteSingleLittleEndian(d.AsSpan(4 * i), samples[i]);
        return d;
    }

    private static float[] ReadFloats(ReadOnlySpan<byte> data)
    {
        var values = new float[data.Length / 4];
        for (int i = 0; i < values.Length; i++)
            values[i] = BinaryPrimitives.ReadSingleLittleEndian(data[(4 * i)..]);
        return values;
    }
}
