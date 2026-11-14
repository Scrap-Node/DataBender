using DataGlitchCore.Core;

namespace DataBender.Core;

/// <summary>Enveloppe min/max par colonne, prête à dessiner sur un canvas (valeurs en [-1, 1]).</summary>
public sealed record WaveformData(float[] Min, float[] Max)
{
    public int Buckets => Min.Length;

    public static WaveformData Empty(int buckets) => new(new float[buckets], new float[buckets]);
}

/// <summary>
/// Extrait une enveloppe de forme d'onde depuis les octets PCM d'un WAV. Tolère
/// les données corrompues : des octets « détruits » deviennent simplement des
/// échantillons aberrants, ce qui est exactement ce qu'on veut visualiser.
/// </summary>
public static class Waveform
{
    /// <summary>
    /// Enveloppe sur la fenêtre <paramref name="view"/> du signal. À fenêtre
    /// réduite, les mêmes <paramref name="buckets"/> couvrent moins de temps :
    /// c'est là que le zoom fait apparaître du détail réel.
    ///
    /// Le signal est lu par fenêtres d'1 Mio : une vue dézoomée parcourt tout
    /// le fichier sans jamais le tenir en mémoire.
    /// </summary>
    public static WaveformData Extract(ByteView fullData, WavFormat fmt, int buckets, ViewWindow view = default)
    {
        ArgumentNullException.ThrowIfNull(fullData);
        if (view.Span <= 0) view = ViewWindow.Full;
        buckets = Math.Max(1, buckets);
        var min = new float[buckets];
        var max = new float[buckets];

        int bytesPerSample = Math.Max(1, fmt.BitsPerSample / 8);
        int channels = Math.Max(1, fmt.Channels);
        int frameSize = bytesPerSample * channels;

        long dataStart = fmt.DataOffset;
        long available = Math.Max(0, Math.Min(fmt.DataLength, fullData.Length - dataStart));
        long total = frameSize > 0 ? available / frameSize : 0;
        if (total <= 0) return WaveformData.Empty(buckets);

        long from = (long)Math.Clamp(view.Start * total, 0, total - 1);
        long to = (long)Math.Clamp(Math.Ceiling(view.End * total), from + 1, total);
        long frames = to - from;

        using var window = new FrameWindow(fullData, dataStart + from * frameSize, frames, frameSize);
        double framesPerBucket = (double)frames / buckets;

        for (int b = 0; b < buckets; b++)
        {
            long f0 = (long)(b * framesPerBucket);
            long f1 = b == buckets - 1 ? frames : (long)((b + 1) * framesPerBucket);
            if (f1 <= f0) f1 = Math.Min(f0 + 1, frames);

            float lo = float.MaxValue, hi = float.MinValue;
            for (long f = f0; f < f1;)
            {
                var data = window.From(f, f1 - f, out int count);
                for (int k = 0; k < count; k++)
                {
                    int baseOff = k * frameSize;
                    float sum = 0f;
                    for (int c = 0; c < channels; c++)
                        sum += PcmCodec.Read(data.Slice(baseOff + c * bytesPerSample, bytesPerSample), fmt);
                    float v = sum / channels;
                    if (v < lo) lo = v;
                    if (v > hi) hi = v;
                }
                f += count;
            }
            if (lo == float.MaxValue) { lo = 0f; hi = 0f; }
            min[b] = Math.Clamp(lo, -1f, 1f);
            max[b] = Math.Clamp(hi, -1f, 1f);
        }

        return new WaveformData(min, max);
    }
}
