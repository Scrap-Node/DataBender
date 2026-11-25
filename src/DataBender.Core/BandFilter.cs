namespace DataBender.Core;

/// <summary>
/// Confine un signal à une bande de fréquences, par STFT + overlap-add.
///
/// Sert à limiter la casse : on détruit les octets normalement, puis on ne garde
/// de la dégradation que ce qui tombe dans la bande choisie. Le grain « databending »
/// est conservé, mais il ne s'entend que dans les fréquences ciblées.
/// </summary>
public static class BandFilter
{
    public const int FftSize = 1024;
    private const int Hop = FftSize / 4;

    /// <summary>
    /// Filtre <paramref name="x"/> en place pour ne garder que [lowHz, highHz].
    /// La normalisation est calculée à partir de la somme des fenêtres au carré,
    /// ce qui donne un gain correct y compris aux deux extrémités du tableau.
    /// </summary>
    public static void ConfineToBand(float[] x, int sampleRate, double lowHz, double highHz)
        => ConfineToBand(x, x.Length, sampleRate, lowHz, highHz, new Scratch());

    /// <summary>
    /// Les tableaux de travail du filtre, réutilisés d'un appel à l'autre par
    /// un même fil, et ce que le filtre a fait de ses fenêtres.
    /// </summary>
    internal sealed class Scratch
    {
        public readonly float[] Re = new float[FftSize];
        public readonly float[] Im = new float[FftSize];
        public float[] Acc = [];
        public float[] Norm = [];

        /// <summary>Fenêtres d'entrée nulle, sautées.</summary>
        public long Skipped;

        /// <summary>Fenêtres filtrées.</summary>
        public long Filtered;
    }

    private static readonly float[] Window = Fft.Hann(FftSize);

    /// <summary>
    /// Filtre les <paramref name="n"/> premières valeurs de <paramref name="x"/>,
    /// comme si le tableau en faisait <paramref name="n"/> : mêmes fenêtres,
    /// même grille, mêmes octets.
    ///
    /// Une fenêtre dont toute l'entrée est nulle n'est pas transformée : sa
    /// FFT, son masque et sa FFT inverse ne rendraient que des zéros, qui
    /// n'ajoutent rien à <c>acc</c> (jamais égal à -0). Seule sa part de
    /// <c>norm</c>, qui ne dépend pas du signal, est comptée. Une destruction
    /// éparse laisse ainsi la plupart des fenêtres de côté.
    /// </summary>
    internal static void ConfineToBand(float[] x, int n, int sampleRate, double lowHz, double highHz, Scratch scratch)
    {
        if (n == 0 || sampleRate <= 0) return;

        if (scratch.Acc.Length < n)
        {
            scratch.Acc = new float[n];
            scratch.Norm = new float[n];
        }
        var acc = scratch.Acc;
        var norm = scratch.Norm;
        Array.Clear(acc, 0, n);
        Array.Clear(norm, 0, n);
        var win = Window;
        var re = scratch.Re;
        var im = scratch.Im;

        double binHz = (double)sampleRate / FftSize;
        int lowBin = (int)Math.Floor(lowHz / binHz);
        int highBin = (int)Math.Ceiling(highHz / binHz);
        int half = FftSize / 2;

        // on démarre avant 0 pour que le tout début reçoive autant de fenêtres que le reste
        for (int start = -FftSize + Hop; start < n; start += Hop)
        {
            // la part de la fenêtre qui tombe dans le tableau
            int i0 = Math.Max(0, -start), i1 = Math.Min(FftSize, n - start);
            if (x.AsSpan(start + i0, i1 - i0).IndexOfAnyExcept(0f) < 0)
            {
                for (int i = i0; i < i1; i++) norm[start + i] += win[i] * win[i];
                scratch.Skipped++;
                continue;
            }
            scratch.Filtered++;

            for (int i = 0; i < FftSize; i++)
            {
                int idx = start + i;
                re[i] = (uint)idx < (uint)n ? x[idx] * win[i] : 0f;
                im[i] = 0f;
            }

            Fft.Transform(re, im, inverse: false);

            // annule hors bande, en gardant la symétrie hermitienne (signal réel)
            for (int k = 0; k <= half; k++)
            {
                if (k >= lowBin && k <= highBin) continue;
                re[k] = 0f; im[k] = 0f;
                int mirror = (FftSize - k) % FftSize;
                re[mirror] = 0f; im[mirror] = 0f;
            }

            Fft.Transform(re, im, inverse: true);

            for (int i = i0; i < i1; i++)
            {
                int idx = start + i;
                acc[idx] += re[i] * win[i];
                norm[idx] += win[i] * win[i];
            }
        }

        for (int i = 0; i < n; i++)
            x[i] = norm[i] > 1e-6f ? acc[i] / norm[i] : 0f;
    }
}
