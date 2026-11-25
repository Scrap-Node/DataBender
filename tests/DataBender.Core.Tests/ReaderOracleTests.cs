using System.Buffers.Binary;
using System.Text;
using DataBender.Core.Tests.Reference;
using DataGlitchCore.Core;
using Xunit;
using Xunit.Sdk;

namespace DataBender.Core.Tests;

/// <summary>
/// L'oracle des lectures (spec dataglitchcore-buffer, §13.1) : sur des WAV
/// tirés au hasard, la détection, les formes d'onde, le spectrogramme,
/// l'export et le confinement à une bande, lus par ByteView, rendent
/// exactement ce que rendait le code d'avant, recopié sous Reference.
///
/// Une seed qui échoue se rejoue seule : <c>DB_ORACLE_SEED=12 dotnet test --filter ReaderOracle</c>.
/// <c>DB_ORACLE_SEEDS=2000</c> en lance davantage.
/// </summary>
public sealed class ReaderOracleTests
{
    public static TheoryData<int> Seeds()
    {
        var data = new TheoryData<int>();
        if (int.TryParse(Environment.GetEnvironmentVariable("DB_ORACLE_SEED"), out int only))
        {
            data.Add(only);
            return data;
        }
        int count = int.TryParse(Environment.GetEnvironmentVariable("DB_ORACLE_SEEDS"), out int n) && n > 0 ? n : 60;
        for (int i = 0; i < count; i++) data.Add(i);
        return data;
    }

    [Theory]
    [MemberData(nameof(Seeds))]
    public async Task Readers_Give_The_Same_Results_As_Before(int seed)
    {
        var rng = new Random(seed);
        var (bytes, shape) = RandomWav.Make(rng);
        try
        {
            await CheckAsync(rng, bytes);
        }
        catch (Exception ex)
        {
            throw new XunitException($"Oracle des lectures : seed {seed} ({shape}, {bytes.Length} o). " +
                                     $"Pour rejouer : DB_ORACLE_SEED={seed} dotnet test --filter ReaderOracle\n\n{ex}");
        }
    }

    private static async Task CheckAsync(Random rng, byte[] bytes)
    {
        var buffer = FileBuffer.FromBytes("essai.wav", (byte[])bytes.Clone());

        var header = MediaProbe.Probe(buffer.Original);
        Assert.Equal(ReferenceMediaProbe.Probe(bytes), header);
        if (header.Wav is not WavFormat wav) return;

        // des octets détruits, en-tête compris parfois : les lectures repartent de l'état courant
        var journal = new OperationJournal(buffer);
        var cache = new EnvelopeCache();
        CheckView(rng, buffer, journal, wav, bytes, bytes, cache);
        var options = new DestructionOptions
        {
            Operator = (DestructionOperator)rng.Next(7),
            Density = rng.NextDouble() * 0.5,
            BlockSize = rng.Next(1, 300),
            Seed = rng.Next(),
            ProtectHeader = rng.Next(4) != 0,
        };
        journal.Apply(DestructionEngine.BuildBatch(buffer, options, header.ToMask(options.ProtectHeader)));
        var current = buffer.Current.ReadAll();

        for (int k = 0; k < 3; k++)
        {
            var view = RandomView(rng);
            int buckets = rng.Next(1, 700);
            AssertSame(ReferenceWaveform.Extract(bytes, wav, buckets, view), Waveform.Extract(buffer.Original, wav, buckets, view));
            AssertSame(ReferenceWaveform.Extract(current, wav, buckets, view), Waveform.Extract(buffer.Current, wav, buckets, view));

            int columns = rng.Next(1, 60), rows = rng.Next(1, 70);
            Assert.Equal(
                ReferenceSpectrogram.Compute(current, wav, columns, rows, view).Cells,
                Spectrogram.Compute(buffer.Current, wav, columns, rows, view).Cells);

            CheckView(rng, buffer, journal, wav, bytes, current, cache);
        }

        var reference = new ReferenceBytes(bytes, current);
        foreach (var kind in new[] { WavExportKind.Raw, WavExportKind.Repaired })
        {
            using var expected = new MemoryStream();
            await ReferenceWavExport.WriteAsync(reference, wav, kind, expected);
            using var actual = new MemoryStream();
            await WavExport.WriteAsync(buffer, wav, kind, actual);
            Assert.True(expected.ToArray().AsSpan().SequenceEqual(actual.ToArray()), $"export {kind} différent");
            Assert.Equal(ReferenceWavExport.Length(reference, wav, kind), WavExport.Length(buffer, wav, kind));
        }

        // une passe confinée à une bande : mêmes plages, mêmes octets
        var band = new BandSelection { LowHz = rng.NextDouble() * 2000, HighHz = 2000 + rng.NextDouble() * 6000 };
        var pass = new DestructionOptions { Operator = DestructionOperator.Xor, Density = 0.2, BlockSize = rng.Next(4, 200), Seed = rng.Next(), ProtectHeader = true };
        using var raw = DestructionEngine.BuildBatch(buffer, pass, header.ToMask(true));
        using var confined = AudioDestruction.BuildBatch(buffer, pass, band, header);
        // la référence ne se sert des écritures brutes que pour l'étendue et l'après : les plages du segment y suffisent
        var rawWrites = raw.Writes().Select(w => new ReferenceEdit((int)w.Offset, w.Old, w.New)).ToList();
        if (band.RestrictsFrequency(FrequencyScale.Nyquist(wav)) && raw.EditCount > 0)
        {
            var expectedEdits = ReferenceAudioDestruction.ConfineToBand(current, wav, rawWrites, band);
            var actual = confined.Writes();
            Assert.Equal(expectedEdits.Count, actual.Count);
            Assert.Equal(expectedEdits.Count, confined.EditCount);
            for (int i = 0; i < expectedEdits.Count; i++)
            {
                var e = expectedEdits[i];
                var a = actual[i];
                Assert.True(e.Offset == a.Offset && e.OldBytes.AsSpan().SequenceEqual(a.Old) && e.NewBytes.AsSpan().SequenceEqual(a.New),
                    $"plage {i} différente : attendue à {e.Offset} ({e.Length} o), obtenue à {a.Offset} ({a.New.Length} o)");
            }
        }
        else
        {
            // toute la bande : la passe brute, telle quelle
            Assert.Equal(raw.EditCount, confined.EditCount);
            Assert.Equal(raw.After.ReadAll(), confined.After.ReadAll());
        }
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    public void ConfineToBand_Gives_The_Same_Bytes_Across_Several_Slices(int seed, int channels)
    {
        // 1,5 million de frames : l'étendue de la passe couvre trois tranches de 2^19 frames, marges comprises
        const int frames = 1_500_000, rate = 44100;
        var rng = new Random(seed);
        int frameSize = 2 * channels;
        var wav = new byte[44 + frames * frameSize];
        "RIFF"u8.CopyTo(wav);
        BitConverter.GetBytes(36 + frames * frameSize).CopyTo(wav, 4);
        "WAVEfmt "u8.CopyTo(wav.AsSpan(8));
        BitConverter.GetBytes(16).CopyTo(wav, 16);
        BitConverter.GetBytes((short)1).CopyTo(wav, 20);
        BitConverter.GetBytes((short)channels).CopyTo(wav, 22);
        BitConverter.GetBytes(rate).CopyTo(wav, 24);
        BitConverter.GetBytes(rate * frameSize).CopyTo(wav, 28);
        BitConverter.GetBytes((short)frameSize).CopyTo(wav, 32);
        BitConverter.GetBytes((short)16).CopyTo(wav, 34);
        "data"u8.CopyTo(wav.AsSpan(36));
        BitConverter.GetBytes(frames * frameSize).CopyTo(wav, 40);
        for (int i = 44; i + 2 <= wav.Length; i += 2)
            BitConverter.GetBytes((short)(8000 * Math.Sin(i * 0.003) + rng.Next(-300, 300))).CopyTo(wav, i);

        var buffer = FileBuffer.FromBytes("long.wav", (byte[])wav.Clone());
        var header = MediaProbe.Probe(buffer.Original);
        var band = new BandSelection { LowHz = 500, HighHz = 3000 };
        var pass = new DestructionOptions { Operator = DestructionOperator.Xor, Density = 0.002, BlockSize = 64, Seed = seed, ProtectHeader = true };

        using var raw = DestructionEngine.BuildBatch(buffer, pass, header.ToMask(true));
        using var confined = AudioDestruction.BuildBatch(buffer, pass, band, header);
        Assert.True(raw.LastOffset - raw.FirstOffset > 2L * (1 << 19) * frameSize, "l'étendue doit couvrir plusieurs tranches");

        var rawWrites = raw.Writes().Select(w => new ReferenceEdit((int)w.Offset, w.Old, w.New)).ToList();
        var expected = ReferenceAudioDestruction.ConfineToBand(wav, header.Wav!, rawWrites, band);
        var actual = confined.Writes();
        Assert.Equal(expected.Count, actual.Count);
        for (int i = 0; i < expected.Count; i++)
            Assert.True(expected[i].Offset == actual[i].Offset && expected[i].NewBytes.AsSpan().SequenceEqual(actual[i].New), $"plage {i} différente");
    }

    /// <summary>La vue lue d'un seul passage (ViewRender) rend ce que rendaient les calculs séparés d'avant.</summary>
    private static void CheckView(Random rng, FileBuffer buffer, OperationJournal journal, WavFormat wav, byte[] original, byte[] current, EnvelopeCache cache)
    {
        var view = RandomView(rng);
        int buckets = rng.Next(1, 700), columns = rng.Next(1, 60), rows = rng.Next(1, 70);
        var r = ViewRender.Render(buffer, journal, wav, view, buckets, columns, rows, cache);
        if (view.Span <= 0) view = ViewWindow.Full;
        AssertSame(ReferenceWaveform.Extract(original, wav, buckets, view), r.Original);
        AssertSame(ReferenceWaveform.Extract(current, wav, buckets, view), r.Current);
        long from = wav.DataOffset + (long)(view.Start * wav.DataLength);
        long length = Math.Max(1, (long)(view.Span * wav.DataLength));
        Assert.True(Bits.Same(DiffMap.Compute(original, current, buckets, (int)from, (int)length), r.Diff), "diff");
        Assert.Equal(ReferenceSpectrogram.Compute(current, wav, columns, rows, view).Cells, r.Spectro.Cells);
    }

    private static ViewWindow RandomView(Random rng) => rng.Next(4) switch
    {
        0 => ViewWindow.Full,
        1 => default,
        _ => new ViewWindow(rng.NextDouble(), rng.NextDouble()),
    };

    private static void AssertSame(WaveformData expected, WaveformData actual)
    {
        Assert.True(Bits.Same(expected.Min, actual.Min), "min");
        Assert.True(Bits.Same(expected.Max, actual.Max), "max");
    }
}

/// <summary>Des WAV de toutes sortes, sains ou non.</summary>
internal static class RandomWav
{
    public static (byte[] Bytes, string Shape) Make(Random rng)
    {
        // format : PCM 8/16/24/32, flottant 32, en EXTENSIBLE parfois, et parfois un format refusé
        (ushort tag, int bits) = rng.Next(7) switch
        {
            0 => ((ushort)1, 8),
            1 => ((ushort)1, 16),
            2 => ((ushort)1, 24),
            3 => ((ushort)1, 32),
            4 => ((ushort)3, 32),
            5 => ((ushort)1, 12),   // refusé
            _ => ((ushort)7, 8),    // µ-law : refusé
        };
        bool extensible = rng.Next(4) == 0;
        int channels = rng.Next(1, 4);
        int rate = new[] { 8000, 22050, 44100, 48000 }[rng.Next(4)];
        int frameSize = Math.Max(1, bits / 8) * channels;

        // de quoi traverser plusieurs fenêtres d'1 Mio, de temps en temps
        int frames = rng.Next(10) == 0 ? rng.Next(300_000, 700_000) / frameSize * 3 : rng.Next(0, 40_000);
        var data = new byte[frames * frameSize];
        for (int i = 0; i < data.Length; i++) data[i] = (byte)(128 + 100 * Math.Sin(i * 0.01 * (1 + i % 7)));
        if (rng.Next(3) == 0) rng.NextBytes(data.AsSpan(0, Math.Min(data.Length, 5000)));

        var fmt = new List<byte>();
        fmt.AddRange(U16(extensible ? (ushort)0xFFFE : tag));
        fmt.AddRange(U16((ushort)channels));
        fmt.AddRange(U32((uint)rate));
        fmt.AddRange(U32((uint)(rate * frameSize)));
        fmt.AddRange(U16((ushort)frameSize));
        fmt.AddRange(U16((ushort)bits));
        if (extensible)
        {
            fmt.AddRange(U16(22));
            fmt.AddRange(U16((ushort)bits));
            fmt.AddRange(U32(0));
            fmt.AddRange(U32(tag));
            fmt.AddRange(new byte[] { 0x00, 0x00, 0x10, 0x00, 0x80, 0x00, 0x00, 0xAA, 0x00, 0x38, 0x9B, 0x71 });
        }

        var body = new List<byte>();
        body.AddRange("WAVE"u8.ToArray());
        if (rng.Next(3) == 0) body.AddRange(Chunk("JUNK", rng.Next(0, 50), rng));
        body.AddRange(Chunk("fmt ", fmt.ToArray()));
        if (rng.Next(3) == 0) body.AddRange(Chunk("LIST", rng.Next(0, 300), rng));
        uint dataSize = rng.Next(8) == 0 ? 0xFFFFFFFF : (uint)data.Length;
        body.AddRange("data"u8.ToArray());
        body.AddRange(U32(dataSize));
        body.AddRange(data);
        if (data.Length % 2 != 0 && rng.Next(4) != 0) body.Add(0);

        // la queue : des chunks bien formés, de taille impaire parfois, puis parfois des octets quelconques
        for (int k = rng.Next(0, 3); k > 0; k--) body.AddRange(Chunk(rng.Next(2) == 0 ? "id3 " : "LIST", rng.Next(0, 3000), rng, padOdd: rng.Next(3) != 0));
        if (rng.Next(4) == 0) body.AddRange("TAG"u8.ToArray().Concat(new byte[rng.Next(0, 125)]));

        var file = new List<byte>();
        file.AddRange("RIFF"u8.ToArray());
        file.AddRange(U32(rng.Next(6) == 0 ? 0 : (uint)body.Count));
        file.AddRange(body);
        var bytes = file.ToArray();

        // coupé n'importe où, comme au cap
        bool cut = rng.Next(5) == 0;
        if (cut) bytes = bytes[..rng.Next(0, bytes.Length + 1)];

        string shape = $"{(extensible ? "EXTENSIBLE " : "")}tag {tag} {bits} bits, {channels} canaux, {frames} frames{(cut ? ", coupé" : "")}";
        return (bytes, shape);
    }

    private static byte[] Chunk(string id, int size, Random rng, bool padOdd = true)
    {
        var content = new byte[size];
        rng.NextBytes(content);
        return Chunk(id, content, padOdd);
    }

    private static byte[] Chunk(string id, byte[] content, bool padOdd = true)
    {
        var bytes = new List<byte>(content.Length + 9);
        bytes.AddRange(Encoding.ASCII.GetBytes(id));
        bytes.AddRange(U32((uint)content.Length));
        bytes.AddRange(content);
        if (content.Length % 2 != 0 && padOdd) bytes.Add(0);
        return bytes.ToArray();
    }

    private static byte[] U16(ushort v)
    {
        var b = new byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(b, v);
        return b;
    }

    private static byte[] U32(uint v)
    {
        var b = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(b, v);
        return b;
    }
}
