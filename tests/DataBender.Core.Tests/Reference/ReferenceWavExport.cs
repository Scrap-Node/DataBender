using System.Buffers;
using System.Buffers.Binary;

namespace DataBender.Core.Tests.Reference;

// ORACLE — ne pas modifier.
//
// WavExport de DataBender avant les lectures par ByteView (main, 0e97f53),
// recopié tel quel (spec dataglitchcore-buffer, §13.1) : les lectures par
// fenêtres doivent rendre exactement les mêmes résultats.

// Depuis DataGlitchCore 0.4.0, WavFormat porte des offsets long : seules des
// conversions en int, sans effet sur des fichiers de moins de 2 Gio, ont été
// ajoutées pour que la copie compile.

internal static class ReferenceWavExport
{
    // multiple de 4 : un échantillon flottant n'est jamais coupé entre deux morceaux
    private const int ChunkSize = 1024 * 1024;

    /// <summary>Le nom proposé pour l'export : <c>son_databent.wav</c>, ou <c>son_databent_brut.wav</c>.</summary>
    public static string FileName(string sourceName, WavExportKind kind)
    {
        string stem = Path.GetFileNameWithoutExtension(sourceName);
        if (string.IsNullOrWhiteSpace(stem)) stem = "sans-titre";
        return stem + (kind == WavExportKind.Raw ? "_databent_brut.wav" : "_databent.wav");
    }

    /// <summary>Taille exacte de l'export, connue avant de l'écrire.</summary>
    public static long Length(ReferenceBytes buffer, WavFormat wav, WavExportKind kind) =>
        kind == WavExportKind.Raw ? buffer.Length : Repair(buffer, wav).Length;

    /// <summary>
    /// Écrit l'export dans <paramref name="destination"/>. Le buffer n'est pas
    /// verrouillé : à l'appelant d'empêcher toute passe pendant l'écriture.
    /// </summary>
    public static async Task WriteAsync(ReferenceBytes buffer, WavFormat wav, WavExportKind kind, Stream destination, CancellationToken ct = default)
    {
        if (kind == WavExportKind.Raw)
        {
            await buffer.WriteCurrentToAsync(destination, ct).ConfigureAwait(false);
            return;
        }

        var layout = Repair(buffer, wav);
        await destination.WriteAsync(layout.Header, ct).ConfigureAwait(false);

        if (IsFloat32(wav))
            await WriteSanitizedAsync(buffer, (int)wav.DataOffset, layout.DataLength, destination, ct).ConfigureAwait(false);
        else
            await buffer.WriteCurrentToAsync(destination, (int)wav.DataOffset, layout.DataLength, ct).ConfigureAwait(false);

        // pas de WriteByte : le corps d'une réponse Kestrel refuse les écritures synchrones
        if (layout.Pad) await destination.WriteAsync(new byte[1], ct).ConfigureAwait(false);
        await destination.WriteAsync(layout.Trailer, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Remplace, dans des échantillons flottants 32 bits little-endian, NaN et
    /// infinis par 0, et borne le reste à [-1, 1].
    /// </summary>
    public static void SanitizeFloat32(Span<byte> samples)
    {
        for (int i = 0; i + 4 <= samples.Length; i += 4)
        {
            var sample = samples.Slice(i, 4);
            float v = BinaryPrimitives.ReadSingleLittleEndian(sample);
            float safe = float.IsFinite(v) ? Math.Clamp(v, -1f, 1f) : 0f;
            // comparaison des bits : -0 et les valeurs déjà saines restent tels quels
            if (BitConverter.SingleToInt32Bits(safe) != BitConverter.SingleToInt32Bits(v))
                BinaryPrimitives.WriteSingleLittleEndian(sample, safe);
        }
    }

    // ---------- interne ----------

    private static bool IsFloat32(WavFormat wav) => wav.AudioFormat == 3 && wav.BitsPerSample == 32;

    /// <summary>Le plan du WAV réparé : en-tête corrigé, part de signal gardée, octet d'alignement, chunks de queue.</summary>
    private sealed record Layout(byte[] Header, int DataLength, bool Pad, byte[] Trailer)
    {
        public long Length => Header.Length + DataLength + (Pad ? 1 : 0) + Trailer.Length;
    }

    private static Layout Repair(ReferenceBytes buffer, WavFormat wav)
    {
        var original = buffer.Original;

        // signal arrêté sur une frame entière : un fichier tronqué au cap peut couper un échantillon
        int blockAlign = Math.Max(1, wav.BitsPerSample / 8) * Math.Max(1, wav.Channels);
        int dataLength = (int)(wav.DataLength - wav.DataLength % blockAlign);
        bool pad = (dataLength & 1) != 0;

        // les chunks de queue commencent après le chunk "data" de l'original, octet d'alignement compris
        long tail = (long)wav.DataOffset + wav.DataLength + (wav.DataLength & 1);
        byte[] trailer = tail < original.Length ? WellFormedChunks(original[(int)tail..]) : [];

        // "RIFF" taille "WAVE" … "data" taille : tout ce qui précède les échantillons
        byte[] header = original[..(int)wav.DataOffset].ToArray();
        long total = header.Length + dataLength + (pad ? 1 : 0) + trailer.Length;
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4), (uint)(total - 8));
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan((int)wav.DataOffset - 4), (uint)dataLength);

        return new Layout(header, dataLength, pad, trailer);
    }

    /// <summary>
    /// Les chunks complets en tête de <paramref name="data"/>, jusqu'au
    /// premier qui ne l'est pas : identifiant illisible (un tag ID3v1 collé
    /// derrière la racine, des octets quelconques) ou taille qui déborde.
    /// </summary>
    private static byte[] WellFormedChunks(ReadOnlySpan<byte> data)
    {
        int end = 0;
        bool padMissing = false;
        while (end + 8 <= data.Length && IsFourCc(data.Slice(end, 4)))
        {
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(end + 4, 4));
            long next = end + 8L + size;
            if (next > data.Length) break;
            end = (int)next;
            if ((size & 1) != 0)
            {
                // l'octet d'alignement manque parfois tout au bout du fichier
                if (end < data.Length) end++;
                else padMissing = true;
            }
        }

        var chunks = new byte[end + (padMissing ? 1 : 0)];
        data[..end].CopyTo(chunks);
        return chunks;
    }

    private static bool IsFourCc(ReadOnlySpan<byte> id)
    {
        foreach (byte b in id)
            if (b is < 0x20 or > 0x7E) return false;
        return true;
    }

    private static async Task WriteSanitizedAsync(ReferenceBytes buffer, int offset, int count, Stream destination, CancellationToken ct)
    {
        byte[] chunk = ArrayPool<byte>.Shared.Rent(Math.Min(ChunkSize, Math.Max(count, 1)));
        try
        {
            for (int done = 0; done < count;)
            {
                int n = Math.Min(Math.Min(ChunkSize, chunk.Length), count - done);
                CopySanitized(buffer, offset + done, chunk.AsSpan(0, n));
                await destination.WriteAsync(chunk.AsMemory(0, n), ct).ConfigureAwait(false);
                done += n;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
        }
    }

    // hors de la méthode async : un ReadOnlySpan n'y survit pas à un await
    private static void CopySanitized(ReferenceBytes buffer, int offset, Span<byte> chunk)
    {
        buffer.Current.Slice(offset, chunk.Length).CopyTo(chunk);
        SanitizeFloat32(chunk);
    }
}


/// <summary>
/// Ce que la référence lisait du FileBuffer d'avant : l'original et l'état
/// courant en entier. Seul ce type remplace FileBuffer dans la copie.
/// </summary>
internal sealed class ReferenceBytes(byte[] original, byte[] current)
{
    public ReadOnlySpan<byte> Original => original;
    public ReadOnlySpan<byte> Current => current;
    public int Length => current.Length;

    public Task WriteCurrentToAsync(Stream destination, CancellationToken ct = default) =>
        destination.WriteAsync(current, ct).AsTask();

    public Task WriteCurrentToAsync(Stream destination, int offset, int count, CancellationToken ct = default) =>
        destination.WriteAsync(current.AsMemory(offset, count), ct).AsTask();
}
