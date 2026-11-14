using System.Buffers.Binary;
using DataGlitchCore.Core;

namespace DataBender.Core.Tests.Reference;

// ORACLE — ne pas modifier.
//
// MediaProbe, Waveform et Spectrogram de DataBender avant les lectures par ByteView (main, 0e97f53),
// recopié tel quel (spec dataglitchcore-buffer, §13.1) : les lectures par
// fenêtres doivent rendre exactement les mêmes résultats.

// Depuis DataGlitchCore 0.4.0, WavFormat porte des offsets long : seules des
// conversions en int, sans effet sur des fichiers de moins de 2 Gio, ont été
// ajoutées pour que la copie compile.

internal static class ReferenceMediaProbe
{
    public static WavHeader Probe(ReadOnlySpan<byte> data)
        => TryParseWav(data, out var info) ? info : WavHeader.Unsupported(data.Length);

    /// <summary>
    /// Parcours à plat des enfants directs de la racine, arrêté au premier
    /// "data". Riff.Walk n'est plus utilisé ici : il lit TOUT le buffer avant
    /// qu'on ait rien regardé (des octets quelconques après "data" — tag ID3v1
    /// collé derrière la racine, chunk de queue mal formé — faisaient rejeter
    /// le fichier entier) et il se fie à la taille de la racine RIFF, souvent
    /// fausse (0, 0xFFFFFFFF d'un flux, trop courte : audio tronqué). Un WAV
    /// n'a besoin d'aucune descente dans les LIST : ils sont sautés comme des
    /// chunks opaques.
    ///
    /// La taille de "data" est bornée à la fin du buffer : ça couvre à la fois
    /// le fichier tronqué au cap RAM et les WAV de flux, dont "data" annonce
    /// 0xFFFFFFFF faute de connaître sa taille à l'écriture.
    /// </summary>
    private static bool TryParseWav(ReadOnlySpan<byte> data, out WavHeader info)
    {
        info = WavHeader.Unsupported(data.Length);
        if (data.Length < 12 || !data[..4].SequenceEqual("RIFF"u8) || !data.Slice(8, 4).SequenceEqual("WAVE"u8))
            return false;

        int format = -1, sampleRate = 0, channels = 0, bits = 0;
        int dataOffset = -1, dataLength = 0;

        long pos = 12;
        while (pos + 8 <= data.Length)
        {
            int at = (int)pos;
            var id = data.Slice(at, 4);
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(at + 4, 4));
            int body = at + 8;

            if (id.SequenceEqual("fmt "u8) && size >= 16 && body + 16 <= data.Length)
            {
                var fmt = data.Slice(body, (int)Math.Min(size, (uint)(data.Length - body)));
                format = ResolveFormat(fmt);
                channels = BinaryPrimitives.ReadInt16LittleEndian(fmt.Slice(2, 2));
                sampleRate = BinaryPrimitives.ReadInt32LittleEndian(fmt.Slice(4, 4));
                bits = BinaryPrimitives.ReadInt16LittleEndian(fmt.Slice(14, 2));
            }
            else if (id.SequenceEqual("data"u8))
            {
                dataOffset = body;
                dataLength = (int)Math.Min(size, (long)(data.Length - body));
                break;
            }

            pos = body + (long)size + (size & 1); // chunks alignés sur 2 octets
        }

        if (dataOffset < 0 || channels <= 0) return false;
        // PCM entier 8/16/24/32 ou flottant 32 : le reste (µ-law, A-law,
        // ADPCM…) serait lu comme du PCM et donnerait une forme d'onde fausse
        bool pcm = format == FormatPcm && bits is 8 or 16 or 24 or 32;
        bool ieee = format == FormatFloat && bits == 32;
        if (!pcm && !ieee) return false;

        var wav = new WavFormat(sampleRate, channels, bits, format, dataOffset, dataLength);
        info = new WavHeader("WAV PCM", dataOffset, dataLength, wav);
        return true;
    }

    private const int FormatPcm = 1, FormatFloat = 3;
    private const ushort FormatExtensible = 0xFFFE;

    // Suffixe commun des GUID KSDATAFORMAT_SUBTYPE_PCM / _IEEE_FLOAT.
    private static ReadOnlySpan<byte> SubFormatSuffix =>
        [0x00, 0x00, 0x10, 0x00, 0x80, 0x00, 0x00, 0xAA, 0x00, 0x38, 0x9B, 0x71];

    /// <summary>
    /// Code de format effectif. WAVE_FORMAT_EXTENSIBLE (0xFFFE, lu en non
    /// signé : en Int16 il valait -2) porte le vrai format dans les 4 premiers
    /// octets de son GUID de sous-format — c'est ce qu'écrivent ffmpeg et les
    /// DAW au-delà de 48 kHz ou de 2 canaux. Sans cette résolution, un WAV
    /// flottant EXTENSIBLE était lu comme de l'entier 32 bits.
    /// </summary>
    private static int ResolveFormat(ReadOnlySpan<byte> fmt)
    {
        ushort tag = BinaryPrimitives.ReadUInt16LittleEndian(fmt);
        if (tag != FormatExtensible) return tag;
        if (fmt.Length < 40 || !fmt.Slice(28, 12).SequenceEqual(SubFormatSuffix)) return -1;
        return (int)BinaryPrimitives.ReadUInt32LittleEndian(fmt.Slice(24, 4));
    }
}

internal static class ReferenceWaveform
{
    /// <summary>
    /// Enveloppe sur la fenêtre <paramref name="view"/> du signal. À fenêtre
    /// réduite, les mêmes <paramref name="buckets"/> couvrent moins de temps :
    /// c'est là que le zoom fait apparaître du détail réel.
    /// </summary>
    public static WaveformData Extract(ReadOnlySpan<byte> fullData, WavFormat fmt, int buckets, ViewWindow view = default)
    {
        if (view.Span <= 0) view = ViewWindow.Full;
        buckets = Math.Max(1, buckets);
        var min = new float[buckets];
        var max = new float[buckets];

        int bytesPerSample = Math.Max(1, fmt.BitsPerSample / 8);
        int channels = Math.Max(1, fmt.Channels);
        int frameSize = bytesPerSample * channels;

        int dataStart = (int)fmt.DataOffset;
        int available = (int)Math.Max(0, Math.Min(fmt.DataLength, fullData.Length - dataStart));
        int total = frameSize > 0 ? available / frameSize : 0;
        if (total <= 0) return WaveformData.Empty(buckets);

        int from = (int)Math.Clamp(view.Start * total, 0, total - 1);
        int to = (int)Math.Clamp(Math.Ceiling(view.End * total), from + 1, total);
        int frames = to - from;

        var data = fullData.Slice(dataStart + from * frameSize, frames * frameSize);
        double framesPerBucket = (double)frames / buckets;

        for (int b = 0; b < buckets; b++)
        {
            int f0 = (int)(b * framesPerBucket);
            int f1 = b == buckets - 1 ? frames : (int)((b + 1) * framesPerBucket);
            if (f1 <= f0) f1 = Math.Min(f0 + 1, frames);

            float lo = float.MaxValue, hi = float.MinValue;
            for (int f = f0; f < f1; f++)
            {
                int baseOff = f * frameSize;
                float sum = 0f;
                for (int c = 0; c < channels; c++)
                    sum += PcmCodec.Read(data.Slice(baseOff + c * bytesPerSample, bytesPerSample), fmt);
                float v = sum / channels;
                if (v < lo) lo = v;
                if (v > hi) hi = v;
            }
            if (lo == float.MaxValue) { lo = 0f; hi = 0f; }
            min[b] = Math.Clamp(lo, -1f, 1f);
            max[b] = Math.Clamp(hi, -1f, 1f);
        }

        return new WaveformData(min, max);
    }
}

internal static class ReferenceSpectrogram
{
    private const int FftSize = 1024;
    // Plancher d'affichage : plus bas, le bruit de fond occupe tout l'écran.
    private const double FloorDb = -78.0;

    public static SpectrogramData Compute(ReadOnlySpan<byte> data, WavFormat wav, int columns, int rows, ViewWindow view = default)
    {
        if (view.Span <= 0) view = ViewWindow.Full;
        columns = Math.Max(1, columns);
        rows = Math.Max(1, rows);

        int frameSize = PcmCodec.FrameSize(wav);
        int available = (int)Math.Max(0, Math.Min(wav.DataLength, data.Length - wav.DataOffset));
        int total = (int)PcmCodec.FrameCount(available, wav);
        if (total < FftSize) return SpectrogramData.Empty(columns, rows);

        // La fenêtre d'analyse déborde forcément des bords de la vue : on la laisse
        // puiser dans le reste du fichier plutôt que de coller du silence, sinon les
        // colonnes extrêmes s'assombrissent à chaque zoom.
        int viewFrom = (int)Math.Clamp(view.Start * total, 0, total - 1);
        int viewTo = (int)Math.Clamp(Math.Ceiling(view.End * total), viewFrom + 1, total);
        int frames = viewTo - viewFrom;

        var cells = new byte[columns * rows];
        var win = Fft.Hann(FftSize);
        var re = new float[FftSize];
        var im = new float[FftSize];
        var mag = new float[FftSize / 2 + 1];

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
            int start = (int)Math.Clamp(center - FftSize / 2, 0, Math.Max(0, total - FftSize));

            for (int i = 0; i < FftSize; i++)
            {
                int off = (int)wav.DataOffset + (start + i) * frameSize;
                float sum = 0f;
                for (int ch = 0; ch < channels; ch++)
                    sum += PcmCodec.Read(data.Slice(off + ch * bytesPerSample, bytesPerSample), wav);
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
