using System.Buffers.Binary;
using System.Text;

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
/// </summary>
public sealed record HeaderInfo(string Format, int PayloadStart, int PayloadLength, WavFormat? Wav)
{
    /// <summary>Le fichier n'est pas un WAV PCM exploitable.</summary>
    public static HeaderInfo Unsupported(int length) => new("non supporté", 0, length, null);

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
}

/// <summary>Détection du format. WAV PCM uniquement — c'est le seul format supporté.</summary>
public static class MediaProbe
{
    public static HeaderInfo Probe(ReadOnlySpan<byte> data)
        => TryParseWav(data, out var info) ? info : HeaderInfo.Unsupported(data.Length);

    private static bool TryParseWav(ReadOnlySpan<byte> data, out HeaderInfo info)
    {
        info = HeaderInfo.Unsupported(data.Length);
        if (data.Length < 12) return false;
        if (!(data[0] == 'R' && data[1] == 'I' && data[2] == 'F' && data[3] == 'F')) return false;
        if (!(data[8] == 'W' && data[9] == 'A' && data[10] == 'V' && data[11] == 'E')) return false;

        int sampleRate = 0, channels = 0, bits = 0, audioFormat = 0;
        int dataOffset = -1, dataLength = 0;

        int pos = 12;
        while (pos + 8 <= data.Length)
        {
            var id = Encoding.ASCII.GetString(data.Slice(pos, 4));
            int chunkSize = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(pos + 4, 4));
            int body = pos + 8;
            if (chunkSize < 0) break;

            if (id == "fmt " && body + 16 <= data.Length)
            {
                audioFormat = BinaryPrimitives.ReadInt16LittleEndian(data.Slice(body, 2));
                channels = BinaryPrimitives.ReadInt16LittleEndian(data.Slice(body + 2, 2));
                sampleRate = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(body + 4, 4));
                bits = BinaryPrimitives.ReadInt16LittleEndian(data.Slice(body + 14, 2));
            }
            else if (id == "data")
            {
                dataOffset = body;
                // borne à ce qui est réellement présent (fichier éventuellement tronqué)
                dataLength = Math.Min(chunkSize, data.Length - body);
                break;
            }

            pos = body + chunkSize + (chunkSize & 1); // chunks alignés sur 2 octets
        }

        if (dataOffset < 0 || channels <= 0 || bits <= 0) return false;
        if (bits != 8 && bits != 16 && bits != 24 && bits != 32) return false;

        var wav = new WavFormat(sampleRate, channels, bits, audioFormat, dataOffset, dataLength);
        info = new HeaderInfo("WAV PCM", dataOffset, dataLength, wav);
        return true;
    }
}
