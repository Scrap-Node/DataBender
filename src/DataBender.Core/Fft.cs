namespace DataBender.Core;

/// <summary>
/// FFT complexe radix-2, en place. Les facteurs de rotation sont accumulés en
/// double : en float, la dérive de précision devient audible sur les fenêtres
/// longues (résidu de bruit dans les bandes censées être supprimées).
/// </summary>
public static class Fft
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
