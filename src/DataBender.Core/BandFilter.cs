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
    {
        int n = x.Length;
        if (n == 0 || sampleRate <= 0) return;

        var acc = new float[n];
        var norm = new float[n];
        var win = Fft.Hann(FftSize);
        var re = new float[FftSize];
        var im = new float[FftSize];

        double binHz = (double)sampleRate / FftSize;
        int lowBin = (int)Math.Floor(lowHz / binHz);
        int highBin = (int)Math.Ceiling(highHz / binHz);
        int half = FftSize / 2;

        // on démarre avant 0 pour que le tout début reçoive autant de fenêtres que le reste
        for (int start = -FftSize + Hop; start < n; start += Hop)
        {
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

            for (int i = 0; i < FftSize; i++)
            {
                int idx = start + i;
                if ((uint)idx >= (uint)n) continue;
                acc[idx] += re[i] * win[i];
                norm[idx] += win[i] * win[i];
            }
        }

        for (int i = 0; i < n; i++)
            x[i] = norm[i] > 1e-6f ? acc[i] / norm[i] : 0f;
    }
}
