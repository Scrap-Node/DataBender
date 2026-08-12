using System.Buffers.Binary;
using DataGlitchCore.Core;

namespace DataBender.Core;

/// <summary>Description du format audio WAV (PCM) parsé depuis les chunks RIFF.</summary>
public sealed record WavFormat(
    int SampleRate,
    int Channels,
    int BitsPerSample,
    int AudioFormat,   // 1 = PCM entier, 3 = IEEE float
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
    /// Traduit ce plancher unique dans le vocabulaire du moteur partagé — le
    /// pont entre "ce que sait le WAV" et "ce que le moteur agnostique protège".
    /// Le WAV n'a qu'un seul en-tête à préserver, donc un plancher suffit ;
    /// c'est l'AVI, avec ses payloads de frame entrelacés d'en-têtes de chunk,
    /// qui a besoin du <see cref="DestructionMask.FromRegions"/> multi-régions.
    /// </summary>
    public DestructionMask ToMask(bool protectHeader) =>
        protectHeader ? DestructionMask.FromPayloadStart(PayloadStart) : DestructionMask.WholeBuffer;
}

/// <summary>Détection du format. WAV PCM uniquement — c'est le seul format supporté.</summary>
public static class MediaProbe
{
    public static WavHeader Probe(ReadOnlySpan<byte> data)
        => TryParseWav(data, out var info) ? info : WavHeader.Unsupported(data.Length);

    /// <summary>
    /// Parcourt les chunks avec <see cref="Riff.Walk"/> (le même parseur que
    /// l'AVI côté DataMosher) plutôt qu'une lecture "à plat" maison : gagne au
    /// passage la traversée des LIST (fréquents dans les WAV exportés par les
    /// DAW, ex. "LIST INFO"), et le rejet explicite d'une taille de chunk hors
    /// de portée d'un offset 32 bits au lieu d'un `break` silencieux.
    ///
    /// Mode tolérant à la troncature obligatoire : <see cref="FileBuffer"/>
    /// coupe au cap RAM, donc tout WAV plus gros que le cap arrive avec un
    /// chunk "data" qui annonce plus d'octets qu'il n'en reste. Sans la
    /// tolérance, ce fichier — par ailleurs parfaitement exploitable jusqu'à
    /// la coupure — serait rejeté comme "non supporté".
    /// </summary>
    private static bool TryParseWav(ReadOnlySpan<byte> data, out WavHeader info)
    {
        info = WavHeader.Unsupported(data.Length);

        IReadOnlyList<RiffChunk> chunks;
        try { chunks = Riff.Walk(data, 0, data.Length, tolerateTruncation: true); }
        catch (RiffFormatException) { return false; }

        if (chunks.Count == 0) return false;
        var root = chunks[0];
        if (root.Id != "RIFF" || root.ListType != "WAVE") return false;

        int sampleRate = 0, channels = 0, bits = 0, audioFormat = 0;
        int dataOffset = -1, dataLength = 0;

        // Chunks de premier niveau seulement : Riff.Walk descend dans les LIST
        // (movi côté AVI, INFO côté WAV) et on ne veut pas y trouver un "data"
        // ou un "fmt " qui appartiendrait à un LIST plutôt qu'au flux audio
        // principal. "cursor" est la position attendue du prochain enfant
        // DIRECT de la racine ; un chunk dont Start ne tombe pas dessus est un
        // descendant d'un LIST déjà traversé — on l'ignore sans avancer le
        // curseur, ce qui fait ressortir exactement les frères de "fmt "/"data".
        int cursor = root.DataStart;
        foreach (var chunk in chunks.Skip(1))
        {
            if (chunk.Start != cursor) continue;
            cursor = chunk.NextStart;

            if (chunk.Id == "fmt " && chunk.DataSize >= 16 && chunk.DataStart + 16 <= data.Length)
            {
                var body = data.Slice(chunk.DataStart, 16);
                audioFormat = BinaryPrimitives.ReadInt16LittleEndian(body[..2]);
                channels = BinaryPrimitives.ReadInt16LittleEndian(body.Slice(2, 2));
                sampleRate = BinaryPrimitives.ReadInt32LittleEndian(body.Slice(4, 4));
                bits = BinaryPrimitives.ReadInt16LittleEndian(body.Slice(14, 2));
            }
            else if (chunk.Id == "data")
            {
                dataOffset = chunk.DataStart;
                // borne à ce qui est réellement présent — la tolérance de
                // Walk le fait déjà pour le chunk lui-même, cette seconde
                // borne protège en plus contre une racine RIFF elle-même
                // tronquée avant ce chunk (DataSize peut alors dépasser
                // data.Length même après le rabotage de Walk).
                dataLength = Math.Min(chunk.DataSize, data.Length - chunk.DataStart);
                break;
            }
        }

        if (dataOffset < 0 || channels <= 0 || bits <= 0) return false;
        if (bits != 8 && bits != 16 && bits != 24 && bits != 32) return false;

        var wav = new WavFormat(sampleRate, channels, bits, audioFormat, dataOffset, dataLength);
        info = new WavHeader("WAV PCM", dataOffset, dataLength, wav);
        return true;
    }
}
