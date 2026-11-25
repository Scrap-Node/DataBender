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
    internal const int FftSize = 1024;

    /// <summary>
    /// Spectrogramme de la fenêtre <paramref name="view"/>. Ne lit que ses
    /// colonnes : une fenêtre d'analyse de <c>FftSize</c> frames par colonne,
    /// quelle que soit la taille du fichier.
    /// </summary>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> annulé : la vue n'est plus attendue.</exception>
    public static SpectrogramData Compute(ByteView data, WavFormat wav, int columns, int rows, ViewWindow view = default, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (view.Span <= 0) view = ViewWindow.Full;
        columns = Math.Max(1, columns);
        rows = Math.Max(1, rows);

        if (SpectrogramPlan.For(wav, data.Length, columns, rows, view) is not { } plan) return SpectrogramData.Empty(columns, rows);

        var cells = new byte[columns * rows];
        var samples = new byte[FftSize * plan.FrameSize];
        // Colonnes rapprochées (vue zoomée) : une fenêtre glissante d'1 Mio en sert
        // plusieurs d'une seule lecture. Colonnes éloignées : une lecture chacune,
        // de la seule fenêtre d'analyse.
        using var window = plan.Dense ? new FrameWindow(data, wav.DataOffset, plan.Total, plan.FrameSize) : null;
        for (int c = 0; c < columns; c++)
        {
            ct.ThrowIfCancellationRequested();
            long start = plan.Start(c);
            if (window is not null) window.Exactly(start, FftSize).CopyTo(samples);
            else data.Read(wav.DataOffset + start * plan.FrameSize, samples);
            plan.Column(samples, cells.AsSpan(c * rows, rows));
        }

        return new SpectrogramData(cells, columns, rows);
    }
}

/// <summary>
/// Le calcul d'un spectrogramme, colonne par colonne : où commence la fenêtre
/// d'analyse de chaque colonne, et ce que ses octets donnent. Partagé par
/// <see cref="Spectrogram.Compute"/> et par la vue lue d'un seul passage
/// (<see cref="ViewRender"/>), pour qu'ils rendent les mêmes cases.
/// </summary>
internal sealed class SpectrogramPlan
{
    private const int FftSize = Spectrogram.FftSize;
    // Plancher d'affichage : plus bas, le bruit de fond occupe tout l'écran.
    private const double FloorDb = -78.0;
    private static readonly float[] Window = Fft.Hann(FftSize);

    private readonly WavFormat _wav;
    private readonly int _columns;
    private readonly int _rows;
    private readonly long _viewFrom;
    private readonly long _frames;
    private readonly int[] _rowLowBin;
    private readonly int[] _rowHighBin;
    private readonly float[] _re = new float[FftSize];
    private readonly float[] _im = new float[FftSize];
    private readonly float[] _mag = new float[FftSize / 2 + 1];

    private SpectrogramPlan(WavFormat wav, long total, int columns, int rows, long viewFrom, long frames)
    {
        _wav = wav;
        Total = total;
        _columns = columns;
        _rows = rows;
        _viewFrom = viewFrom;
        _frames = frames;
        FrameSize = PcmCodec.FrameSize(wav);
        Dense = (double)frames / columns * FrameSize < 256 * 1024;

        // pré-calcul des bornes de bins pour chaque ligne de l'affichage (log)
        double nyquist = FrequencyScale.Nyquist(wav);
        double binHz = (double)wav.SampleRate / FftSize;
        _rowLowBin = new int[rows];
        _rowHighBin = new int[rows];
        for (int r = 0; r < rows; r++)
        {
            double f0 = FrequencyScale.FromPosition(r / (double)rows, nyquist);
            double f1 = FrequencyScale.FromPosition((r + 1) / (double)rows, nyquist);
            _rowLowBin[r] = Math.Clamp((int)Math.Floor(f0 / binHz), 0, FftSize / 2);
            _rowHighBin[r] = Math.Clamp((int)Math.Ceiling(f1 / binHz), _rowLowBin[r], FftSize / 2);
        }
    }

    /// <summary>Le plan d'une vue, ou null si le signal est trop court pour une seule fenêtre d'analyse.</summary>
    public static SpectrogramPlan? For(WavFormat wav, long length, int columns, int rows, ViewWindow view)
    {
        long available = Math.Max(0, Math.Min(wav.DataLength, length - wav.DataOffset));
        long total = PcmCodec.FrameCount(available, wav);
        if (total < FftSize) return null;

        // La fenêtre d'analyse déborde forcément des bords de la vue : on la laisse
        // puiser dans le reste du fichier plutôt que de coller du silence, sinon les
        // colonnes extrêmes s'assombrissent à chaque zoom.
        long viewFrom = (long)Math.Clamp(view.Start * total, 0, total - 1);
        long viewTo = (long)Math.Clamp(Math.Ceiling(view.End * total), viewFrom + 1, total);
        return new SpectrogramPlan(wav, total, columns, rows, viewFrom, viewTo - viewFrom);
    }

    /// <summary>Frames du signal.</summary>
    public long Total { get; }

    public int FrameSize { get; }

    /// <summary>Colonnes à moins de 256 Kio l'une de l'autre.</summary>
    public bool Dense { get; }

    /// <summary>Première frame de la fenêtre d'analyse de la colonne <paramref name="column"/> : centrée sur la colonne, bornée au fichier entier.</summary>
    public long Start(int column)
    {
        long center = _viewFrom + (long)((column + 0.5) / _columns * _frames);
        return Math.Clamp(center - FftSize / 2, 0, Math.Max(0, Total - FftSize));
    }

    /// <summary>Les cases d'une colonne, à partir des octets de sa fenêtre d'analyse (<c>FftSize</c> frames).</summary>
    public void Column(ReadOnlySpan<byte> samples, Span<byte> cells)
    {
        var re = _re;
        var im = _im;
        var mag = _mag;
        var win = Window;
        PcmFrames.Mix(samples[..(FftSize * FrameSize)], _wav, re);
        for (int i = 0; i < FftSize; i++)
        {
            re[i] *= win[i];
            im[i] = 0f;
        }

        Fft.Transform(re, im, inverse: false);

        for (int k = 0; k < mag.Length; k++)
            mag[k] = MathF.Sqrt(re[k] * re[k] + im[k] * im[k]);

        for (int r = 0; r < _rows; r++)
        {
            float peak = 0f;
            for (int k = _rowLowBin[r]; k <= _rowHighBin[r]; k++)
                if (mag[k] > peak) peak = mag[k];

            // dB normalisés : l'échelle linéaire écrase tout sauf les pics
            double db = 20.0 * Math.Log10(Math.Max(peak, 1e-9) * 2.0 / (FftSize / 2.0));
            double norm = Math.Clamp((db - FloorDb) / -FloorDb, 0, 1);
            cells[r] = (byte)(norm * 255);
        }
    }
}
