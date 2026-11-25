namespace DataBender.Core.Tests.Reference;

// ORACLE — ne pas modifier.
//
// BandFilter et Fft de DataBender avant le saut des fenêtres nulles (main,
// c60898a), recopiés tels quels : le filtre d'aujourd'hui doit rendre les
// mêmes flottants, au bit près.

internal static class ReferenceFft
{
    /// <summary>La taille doit être une puissance de deux.</summary>
    public static void Transform(float[] re, float[] im, bool inverse)
    {
        int n = re.Length;
        if (n <= 1) return;
        if ((n & (n - 1)) != 0) throw new ArgumentException("La taille de FFT doit être une puissance de deux.", nameof(re));

        // permutation par inversion de bits
        for (int i = 1, j = 0; i < n; i++)
        {
            int bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1) j ^= bit;
            j ^= bit;
            if (i < j)
            {
                (re[i], re[j]) = (re[j], re[i]);
                (im[i], im[j]) = (im[j], im[i]);
            }
        }

        for (int len = 2; len <= n; len <<= 1)
        {
            double ang = 2 * Math.PI / len * (inverse ? 1 : -1);
            double wr = Math.Cos(ang), wi = Math.Sin(ang);
            int half = len >> 1;
            for (int i = 0; i < n; i += len)
            {
                double cr = 1, ci = 0;
                for (int k = 0; k < half; k++)
                {
                    int a = i + k, b = a + half;
                    double xr = re[b] * cr - im[b] * ci;
                    double xi = re[b] * ci + im[b] * cr;
                    re[b] = (float)(re[a] - xr);
                    im[b] = (float)(im[a] - xi);
                    re[a] = (float)(re[a] + xr);
                    im[a] = (float)(im[a] + xi);
                    double ncr = cr * wr - ci * wi;
                    ci = cr * wi + ci * wr;
                    cr = ncr;
                }
            }
        }

        if (inverse)
        {
            for (int i = 0; i < n; i++) { re[i] /= n; im[i] /= n; }
        }
    }

    /// <summary>Fenêtre de Hann, utilisée à l'analyse et à la synthèse.</summary>
    public static float[] Hann(int size)
    {
        var w = new float[size];
        for (int i = 0; i < size; i++)
            w[i] = (float)(0.5 * (1 - Math.Cos(2 * Math.PI * i / size)));
        return w;
    }
}

internal static class ReferenceBandFilter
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
        var win = ReferenceFft.Hann(FftSize);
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

            ReferenceFft.Transform(re, im, inverse: false);

            // annule hors bande, en gardant la symétrie hermitienne (signal réel)
            for (int k = 0; k <= half; k++)
            {
                if (k >= lowBin && k <= highBin) continue;
                re[k] = 0f; im[k] = 0f;
                int mirror = (FftSize - k) % FftSize;
                re[mirror] = 0f; im[mirror] = 0f;
            }

            ReferenceFft.Transform(re, im, inverse: true);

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
