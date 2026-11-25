using DataBender.Core.Tests.Reference;
using DataGlitchCore.Core;
using Xunit;

namespace DataBender.Core.Tests;

/// <summary>
/// Le confinement à une bande, accéléré, rend les mêmes octets qu'avant : le
/// filtre qui saute les fenêtres nulles rend les flottants du filtre d'avant
/// (ReferenceBandFilter), et la passe filtrée en parallèle, par tranches de
/// toutes tailles et sur un nombre de fils quelconque, rend les plages de
/// ReferenceAudioDestruction.
/// </summary>
public sealed class ConfineToBandTests
{
    [Theory]
    [InlineData(0, 3000, 0.15, false)]   // dense : presque aucune fenêtre nulle
    [InlineData(1, 40_000, 0.3, true)]   // épars, comme une destruction par blocs : la plupart des fenêtres sautées
    [InlineData(2, 700, 0.5, false)]     // plus court qu'une fenêtre et demie
    [InlineData(3, 9000, 0, false)]      // tout à zéro
    public void BandFilter_Gives_The_Same_Floats_As_Before(int seed, int n, double density, bool bursts)
    {
        var rng = new Random(seed);
        var x = new float[n];
        for (int i = 0; i < n; i++)
        {
            // en salves : deux blocs détruits, le reste intact
            if (bursts && !(i is >= 10_000 and < 10_300 || i is >= 31_000 and < 31_064)) continue;
            if (rng.NextDouble() >= density) continue;
            x[i] = rng.Next(20) switch
            {
                0 => float.NaN,
                1 => float.PositiveInfinity,
                2 => -0f,
                _ => (float)(rng.NextDouble() - 0.5),
            };
        }
        // des -0 au milieu des zéros : la soustraction de deux flottants en donne
        if (n > 10) x[n / 2] = -0f;

        var expected = (float[])x.Clone();
        ReferenceBandFilter.ConfineToBand(expected, 44100, 500, 4000);

        var actual = (float[])x.Clone();
        BandFilter.ConfineToBand(actual, 44100, 500, 4000);
        AssertSameBits(expected, actual);

        // la même chose sur les n premières valeurs d'un tableau plus long, tableaux de travail réutilisés
        var scratch = new BandFilter.Scratch();
        for (int round = 0; round < 2; round++)
        {
            var longer = new float[n + 5000];
            x.CopyTo(longer, 0);
            longer.AsSpan(n).Fill(0.25f);
            BandFilter.ConfineToBand(longer, n, 44100, 500, 4000, scratch);
            AssertSameBits(expected, longer.AsSpan(0, n).ToArray());
        }
        if (density == 0) Assert.Equal(0, scratch.Filtered);
        if (bursts) Assert.True(scratch.Skipped > scratch.Filtered, $"{scratch.Skipped} fenêtres sautées, {scratch.Filtered} filtrées");
    }

    public static TheoryData<ushort, int, int, int, int, long, double> Passes() => new()
    {
        // format (tag, bits), canaux, frames d'une tranche, fils, budget, densité
        { 1, 16, 1, 4096, 1, 64L << 20, 0.05 },
        { 1, 16, 1, 4096, 4, 64L << 20, 0.05 },
        { 1, 16, 2, 8192, 3, 64L << 20, 0.002 },
        { 1, 16, 3, 4096, 4, 64L << 20, 0.15 },
        { 1, 16, 2, 1 << 19, 4, 64L << 20, 0.01 },   // la taille de l'app : une seule tranche en vol pour ce fichier
        { 1, 16, 2, 4096, 4, 300_000, 0.05 },        // budget serré : moins de tranches en vol, moins de fils
        { 1, 8, 1, 4096, 1, 64L << 20, 0.05 },
        { 1, 8, 2, 4096, 3, 64L << 20, 0.05 },
        { 1, 24, 1, 4096, 2, 64L << 20, 0.05 },
        { 1, 24, 2, 4096, 4, 64L << 20, 0.002 },
        { 1, 24, 6, 4096, 4, 64L << 20, 0.05 },
        { 1, 32, 2, 4096, 1, 64L << 20, 0.05 },
        { 1, 32, 2, 4096, 4, 64L << 20, 0.05 },
        { 3, 32, 1, 4096, 3, 64L << 20, 0.05 },
        { 3, 32, 2, 4096, 4, 64L << 20, 0.15 },      // flottants aberrants compris : le XOR en fait des NaN et des infinis
        { 3, 32, 2, 4096, 1, 64L << 20, 0.002 },
    };

    [Theory]
    [MemberData(nameof(Passes))]
    public void A_Parallel_Pass_Gives_The_Same_Bytes_As_Before(ushort tag, int bits, int channels, int chunkFrames, int workers, long budget, double density)
    {
        var wav = ToneWav.Build(tag, bits, channels, frames: 200_000, seed: channels * 7 + workers + bits);
        var buffer = FileBuffer.FromBytes("essai.wav", (byte[])wav.Clone());
        var header = MediaProbe.Probe(buffer.Original);
        var band = new BandSelection { LowHz = 300, HighHz = 2500 };
        var options = new DestructionOptions
        {
            Operator = DestructionOperator.Xor, Density = density, BlockSize = 64, Seed = channels + workers, ProtectHeader = true,
            XorMask = 0xFF,
        };
        (options.RegionStart, options.RegionEnd) = header.ToFileRegion(0.05, 0.95, buffer.Length, true);

        using var raw = DestructionEngine.BuildBatch(buffer, options, header.ToMask(true));
        Assert.True(raw.EditCount > 0);
        using var confined = AudioDestruction.ConfineToBand(buffer, header.Wav!, raw, band,
            new AudioDestruction.ConfineOptions(chunkFrames, workers, budget), out var stats)!;

        // l'oracle filtre avec la copie du filtre d'avant : il ne dépend pas du code vérifié
        var rawWrites = raw.Writes().Select(w => new ReferenceEdit((int)w.Offset, w.Old, w.New)).ToList();
        var expected = ReferenceAudioDestruction.ConfineToBand(wav, header.Wav!, rawWrites, band);
        var actual = confined.Writes();
        Assert.Equal(expected.Count, actual.Count);
        for (int i = 0; i < expected.Count; i++)
            Assert.True(expected[i].Offset == actual[i].Offset && expected[i].NewBytes.AsSpan().SequenceEqual(actual[i].New), $"plage {i} différente");

        // le chemin voulu a bien été pris
        if (workers > 1 && budget >= 64L << 20 && chunkFrames < 100_000) Assert.True(stats.Workers > 1 && stats.ChunksInFlight > 1, stats.ToString());
        if (budget < 1 << 20) Assert.True(stats.ChunksInFlight * stats.Workers < workers * workers, stats.ToString());
        if (density <= 0.002) Assert.True(stats.WindowsSkipped > 0, stats.ToString());
    }

    [Fact]
    public void A_Chunk_Must_Follow_The_Filter_Grid()
    {
        var wav = ToneWav.Build(1, frames: 20_000, seed: 1);
        var buffer = FileBuffer.FromBytes("essai.wav", wav);
        var header = MediaProbe.Probe(buffer.Original);
        var options = new DestructionOptions { Operator = DestructionOperator.Zero, Density = 0.1, BlockSize = 32, Seed = 1, ProtectHeader = true };
        using var raw = DestructionEngine.BuildBatch(buffer, options, header.ToMask(true));

        Assert.Throws<ArgumentOutOfRangeException>(() => AudioDestruction.ConfineToBand(buffer, header.Wav!, raw,
            new BandSelection { LowHz = 300, HighHz = 2500 }, new AudioDestruction.ConfineOptions(1000, 2, 64L << 20), out _));
    }

    private static void AssertSameBits(float[] expected, float[] actual)
    {
        Assert.Equal(expected.Length, actual.Length);
        for (int i = 0; i < expected.Length; i++)
            Assert.True(BitConverter.SingleToInt32Bits(expected[i]) == BitConverter.SingleToInt32Bits(actual[i]),
                $"échantillon {i} : {expected[i]} attendu, {actual[i]} obtenu");
    }
}

/// <summary>Un WAV à 44,1 kHz, sinus et bruit, dans le format et le nombre de canaux voulus.</summary>
internal static class ToneWav
{
    public static byte[] Build(int channels, int frames, int seed) => Build(1, 16, channels, frames, seed);

    public static byte[] Build(ushort tag, int bits, int channels, int frames, int seed)
    {
        const int rate = 44100;
        int bytesPerSample = bits / 8, frameSize = bytesPerSample * channels;
        var rng = new Random(seed);
        var wav = new byte[44 + frames * frameSize];
        "RIFF"u8.CopyTo(wav);
        BitConverter.GetBytes(36 + frames * frameSize).CopyTo(wav, 4);
        "WAVEfmt "u8.CopyTo(wav.AsSpan(8));
        BitConverter.GetBytes(16).CopyTo(wav, 16);
        BitConverter.GetBytes(tag).CopyTo(wav, 20);
        BitConverter.GetBytes((short)channels).CopyTo(wav, 22);
        BitConverter.GetBytes(rate).CopyTo(wav, 24);
        BitConverter.GetBytes(rate * frameSize).CopyTo(wav, 28);
        BitConverter.GetBytes((short)frameSize).CopyTo(wav, 32);
        BitConverter.GetBytes((short)bits).CopyTo(wav, 34);
        "data"u8.CopyTo(wav.AsSpan(36));
        BitConverter.GetBytes(frames * frameSize).CopyTo(wav, 40);
        for (int i = 0; i < frames * channels; i++)
        {
            double v = 0.25 * Math.Sin(i * 0.003 / channels) + (rng.NextDouble() - 0.5) * 0.02;
            var s = wav.AsSpan(44 + i * bytesPerSample, bytesPerSample);
            switch (bits)
            {
                case 8: s[0] = (byte)Math.Clamp(128 + v * 127, 0, 255); break;
                case 16: BitConverter.TryWriteBytes(s, (short)(v * 32767)); break;
                case 24:
                    int i24 = (int)(v * 8388607);
                    s[0] = (byte)i24; s[1] = (byte)(i24 >> 8); s[2] = (byte)(i24 >> 16);
                    break;
                case 32 when tag == 3: BitConverter.TryWriteBytes(s, (float)v); break;
                default: BitConverter.TryWriteBytes(s, (int)(v * int.MaxValue)); break;
            }
        }
        return wav;
    }
}
