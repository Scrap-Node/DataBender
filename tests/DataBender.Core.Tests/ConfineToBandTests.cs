using DataBender.Core.Tests.Reference;
using Xunit;

namespace DataBender.Core.Tests;

/// <summary>
/// Le confinement à une bande, accéléré, rend les mêmes octets qu'avant : le
/// filtre qui saute les fenêtres nulles rend les flottants du filtre d'avant
/// (ReferenceBandFilter).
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

    private static void AssertSameBits(float[] expected, float[] actual)
    {
        Assert.Equal(expected.Length, actual.Length);
        for (int i = 0; i < expected.Length; i++)
            Assert.True(BitConverter.SingleToInt32Bits(expected[i]) == BitConverter.SingleToInt32Bits(actual[i]),
                $"échantillon {i} : {expected[i]} attendu, {actual[i]} obtenu");
    }
}
