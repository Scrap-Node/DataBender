using DataGlitchCore.Core;

namespace DataBender.Core;

/// <summary>
/// Spectrogramme prêt à dessiner : une intensité par (colonne, ligne), quantifiée
/// sur un octet. Envoyer des float au navigateur ferait ~10× le volume pour un
/// écart invisible à l'écran.
/// Ligne 0 = grave, ligne <c>Rows-1</c> = aigu, sur l'échelle log de
/// <see cref="FrequencyScale"/> pour rester aligné avec le curseur de bande.
/// </summary>
public sealed record SpectrogramData(byte[] Cells, int Columns, int Rows)
{
    public static SpectrogramData Empty(int columns, int rows) => new(new byte[columns * rows], columns, rows);
}

public static class Spectrogram
{
    private const int FftSize = 1024;
    // Plancher d'affichage : plus bas, le bruit de fond occupe tout l'écran.
    private const double FloorDb = -78.0;

    /// <summary>
    /// Spectrogramme de la fenêtre <paramref name="view"/>. Ne lit que ses
    /// colonnes : une fenêtre d'analyse de <c>FftSize</c> frames par colonne,
    /// quelle que soit la taille du fichier.
    /// </summary>
    public static SpectrogramData Compute(ByteView data, WavFormat wav, int columns, int rows, ViewWindow view = default)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (view.Span <= 0) view = ViewWindow.Full;
        columns = Math.Max(1, columns);
        rows = Math.Max(1, rows);

        int frameSize = PcmCodec.FrameSize(wav);
        long available = Math.Max(0, Math.Min(wav.DataLength, data.Length - wav.DataOffset));
        long total = PcmCodec.FrameCount(available, wav);
        if (total < FftSize) return SpectrogramData.Empty(columns, rows);

        // La fenêtre d'analyse déborde forcément des bords de la vue : on la laisse
        // puiser dans le reste du fichier plutôt que de coller du silence, sinon les
        // colonnes extrêmes s'assombrissent à chaque zoom.
        long viewFrom = (long)Math.Clamp(view.Start * total, 0, total - 1);
        long viewTo = (long)Math.Clamp(Math.Ceiling(view.End * total), viewFrom + 1, total);
        long frames = viewTo - viewFrom;

        var cells = new byte[columns * rows];
        var win = Fft.Hann(FftSize);
        var re = new float[FftSize];
        var im = new float[FftSize];
        var mag = new float[FftSize / 2 + 1];
        var samples = new byte[FftSize * frameSize];
        // Colonnes rapprochées (vue zoomée) : une fenêtre glissante d'1 Mio en sert
        // plusieurs d'une seule lecture. Colonnes éloignées : une lecture chacune,
        // de la seule fenêtre d'analyse.
        bool dense = (double)frames / columns * frameSize < 256 * 1024;
        using var window = dense ? new FrameWindow(data, wav.DataOffset, total, frameSize) : null;

        double nyquist = FrequencyScale.Nyquist(wav);
        double binHz = (double)wav.SampleRate / FftSize;
        int channels = Math.Max(1, wav.Channels);
        int bytesPerSample = PcmCodec.BytesPerSample(wav);

        // pré-calcul des bornes de bins pour chaque ligne de l'affichage (log)
        var rowLowBin = new int[rows];
        var rowHighBin = new int[rows];
        for (int r = 0; r < rows; r++)
        {
            double f0 = FrequencyScale.FromPosition(r / (double)rows, nyquist);
            double f1 = FrequencyScale.FromPosition((r + 1) / (double)rows, nyquist);
            rowLowBin[r] = Math.Clamp((int)Math.Floor(f0 / binHz), 0, FftSize / 2);
            rowHighBin[r] = Math.Clamp((int)Math.Ceiling(f1 / binHz), rowLowBin[r], FftSize / 2);
        }

        for (int c = 0; c < columns; c++)
        {
            // fenêtre centrée sur la colonne, bornée au fichier entier
            long center = viewFrom + (long)((c + 0.5) / columns * frames);
            long start = Math.Clamp(center - FftSize / 2, 0, Math.Max(0, total - FftSize));
            if (window is not null) window.Exactly(start, FftSize).CopyTo(samples);
            else data.Read(wav.DataOffset + start * frameSize, samples);

            for (int i = 0; i < FftSize; i++)
            {
                int off = i * frameSize;
                float sum = 0f;
                for (int ch = 0; ch < channels; ch++)
                    sum += PcmCodec.Read(samples.AsSpan(off + ch * bytesPerSample, bytesPerSample), wav);
                re[i] = sum / channels * win[i];
                im[i] = 0f;
            }

            Fft.Transform(re, im, inverse: false);

            for (int k = 0; k < mag.Length; k++)
                mag[k] = MathF.Sqrt(re[k] * re[k] + im[k] * im[k]);

            for (int r = 0; r < rows; r++)
            {
                float peak = 0f;
                for (int k = rowLowBin[r]; k <= rowHighBin[r]; k++)
                    if (mag[k] > peak) peak = mag[k];

                // dB normalisés : l'échelle linéaire écrase tout sauf les pics
                double db = 20.0 * Math.Log10(Math.Max(peak, 1e-9) * 2.0 / (FftSize / 2.0));
                double norm = Math.Clamp((db - FloorDb) / -FloorDb, 0, 1);
                cells[c * rows + r] = (byte)(norm * 255);
            }
        }

        return new SpectrogramData(cells, columns, rows);
    }
}
