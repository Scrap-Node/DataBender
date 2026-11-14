using System.Buffers.Binary;
using DataGlitchCore.Core;

namespace DataBender.Core;

/// <summary>Description du format audio WAV (PCM) parsé depuis les chunks RIFF.</summary>
public sealed record WavFormat(
    int SampleRate,
    int Channels,
    int BitsPerSample,
    int AudioFormat,   // 1 = PCM entier, 3 = IEEE float (EXTENSIBLE ramené à son sous-format)
    int DataOffset,    // offset du 1er octet d'échantillon
    int DataLength);   // longueur annoncée du chunk data (bornée à ce qui est présent)

/// <summary>
/// Structure du fichier : <see cref="PayloadStart"/> (début des échantillons) sert
/// à la protection de header lors de la destruction.
///
/// Nommé "WavHeader" et non "HeaderInfo" : le cœur partagé a son propre
/// <c>DataGlitchCore.Core.HeaderInfo</c> (un plancher nu, <c>int</c> seul),
/// et les deux namespaces sont importés côte à côte dans l'UI — un même nom
/// y serait ambigu. Celui-ci porte en plus les métadonnées d'affichage
/// (<see cref="Format"/>, <see cref="Duration"/>) que le type partagé,
/// délibérément agnostique au format, n'a pas à connaître.
/// </summary>
public sealed record WavHeader(string Format, int PayloadStart, int PayloadLength, WavFormat? Wav)
{
    /// <summary>Le fichier n'est pas un WAV PCM exploitable.</summary>
    public static WavHeader Unsupported(int length) => new("non supporté", 0, length, null);

    /// <summary>Durée du signal, déduite du débit ; null si le format est inconnu.</summary>
    public TimeSpan? Duration
    {
        get
        {
            if (Wav is null) return null;
            int bytesPerFrame = Math.Max(1, Wav.BitsPerSample / 8) * Math.Max(1, Wav.Channels);
            if (Wav.SampleRate <= 0) return null;
            return TimeSpan.FromSeconds((double)Wav.DataLength / bytesPerFrame / Wav.SampleRate);
        }
    }

    /// <summary>
    /// Traduit la protection dans le vocabulaire du moteur partagé. Protégé =
    /// seul le chunk "data" est destructible : ni l'en-tête, ni les chunks qui
    /// le suivent (LIST INFO, id3 avec pochette, cue…), que l'ancien plancher
    /// sans borne droite livrait à la destruction. Non protégé = tout le
    /// buffer, ce que promet la case "Protéger le header" une fois décochée.
    /// </summary>
    public DestructionMask ToMask(bool protectHeader) =>
        protectHeader
            ? DestructionMask.FromRegions([new ByteRange(PayloadStart, PayloadStart + PayloadLength)])
            : DestructionMask.WholeBuffer;

    /// <summary>
    /// Zone de l'UI → zone du moteur. Poignées, waveform et diff sont en
    /// fractions du SIGNAL (chunk "data") ; <c>DestructionOptions.RegionStart/End</c>
    /// sont en fractions du FICHIER, que le moteur multiplie par sa longueur.
    /// Sans conversion, tout ce qui n'est pas du signal (en-tête, id3 en queue)
    /// décale la destruction par rapport aux poignées — jusqu'à la faire tomber
    /// entièrement dans les métadonnées.
    ///
    /// Header non protégé : une poignée posée sur un bord du signal s'étend
    /// jusqu'au bord du fichier, sinon décocher la case n'aurait plus d'effet.
    /// </summary>
    public (double Start, double End) ToFileRegion(double signalStart, double signalEnd, int bufferLength, bool protectHeader)
    {
        if (bufferLength <= 0) return (0, 0);
        double lo = Math.Clamp(Math.Min(signalStart, signalEnd), 0, 1);
        double hi = Math.Clamp(Math.Max(signalStart, signalEnd), 0, 1);
        long from = PayloadStart + (long)(lo * PayloadLength);
        long to = PayloadStart + (long)(hi * PayloadLength);
        if (!protectHeader)
        {
            if (lo <= 0) from = 0;
            if (hi >= 1) to = bufferLength;
        }
        // +0,5 : le moteur tronque fraction × longueur, on retombe ainsi pile
        // sur l'octet voulu au lieu de celui d'avant
        return (Math.Min(1, (from + 0.5) / bufferLength), Math.Min(1, (to + 0.5) / bufferLength));
    }
}

/// <summary>Détection du format. WAV PCM uniquement — c'est le seul format supporté.</summary>
public static class MediaProbe
{
    /// <summary>
    /// Lit l'en-tête d'un état du fichier : seulement les en-têtes de chunk et
    /// le corps de "fmt ", jamais les échantillons.
    /// </summary>
    public static WavHeader Probe(ByteView data)
    {
        ArgumentNullException.ThrowIfNull(data);
        // RiffChunk et WavFormat restent sur 32 bits jusqu'au lot 2 de DataGlitchCore#7
        int length = (int)Math.Min(data.Length, int.MaxValue);
        return TryParseWav(data, length, out var info) ? info : WavHeader.Unsupported(length);
    }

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
    private static bool TryParseWav(ByteView data, int length, out WavHeader info)
    {
        info = WavHeader.Unsupported(length);
        Span<byte> head = stackalloc byte[12];
        if (length < 12) return false;
        data.Read(0, head);
        if (!head[..4].SequenceEqual("RIFF"u8) || !head.Slice(8, 4).SequenceEqual("WAVE"u8))
            return false;

        int format = -1, sampleRate = 0, channels = 0, bits = 0;
        int dataOffset = -1, dataLength = 0;

        // assez pour WAVE_FORMAT_EXTENSIBLE et son GUID de sous-format, tout ce que lit ResolveFormat
        Span<byte> fmtBytes = stackalloc byte[ExtensibleFmtLength];
        Span<byte> header = stackalloc byte[8];
        long pos = 12;
        while (pos + 8 <= length)
        {
            int at = (int)pos;
            data.Read(at, header);
            var id = header[..4];
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(4, 4));
            int body = at + 8;

            if (id.SequenceEqual("fmt "u8) && size >= 16 && body + 16 <= length)
            {
                int fmtLength = (int)Math.Min(size, (uint)(length - body));
                var fmt = fmtBytes[..Math.Min(fmtLength, ExtensibleFmtLength)];
                data.Read(body, fmt);
                format = ResolveFormat(fmt);
                channels = BinaryPrimitives.ReadInt16LittleEndian(fmt.Slice(2, 2));
                sampleRate = BinaryPrimitives.ReadInt32LittleEndian(fmt.Slice(4, 4));
                bits = BinaryPrimitives.ReadInt16LittleEndian(fmt.Slice(14, 2));
            }
            else if (id.SequenceEqual("data"u8))
            {
                dataOffset = body;
                dataLength = (int)Math.Min(size, (long)(length - body));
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

    /// <summary>Corps de "fmt " lu au plus : celui de WAVE_FORMAT_EXTENSIBLE, GUID de sous-format compris.</summary>
    private const int ExtensibleFmtLength = 40;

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
