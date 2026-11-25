using System.Buffers;
using System.Buffers.Binary;
using DataGlitchCore.Core;

namespace DataBender.Core;

/// <summary>Ce que produit l'export.</summary>
public enum WavExportKind
{
    /// <summary>
    /// Lisible partout, le glitch des échantillons intact : l'en-tête de
    /// l'original, des tailles justes, et en flottant ni NaN, ni infini, ni
    /// valeur hors de [-1, 1].
    /// </summary>
    Repaired,

    /// <summary>Les octets tels quels, en-tête compris : le glitch brut, au risque d'être illisible.</summary>
    Raw,
}

/// <summary>
/// L'export d'un WAV détruit, écrit en flux depuis le buffer courant, sans le
/// copier en entier.
///
/// Le réparé ne diffère du brut que là où le brut risque d'être illisible.
/// Avec l'en-tête protégé, en PCM entier et sans troncature, les deux sont
/// identiques à l'octet près, aux chunks de queue mal formés près. Le réparé :
/// <list type="bullet">
/// <item>reprend l'en-tête de l'original, que les passes ne touchent jamais,
/// et donc le format lu à l'import ;</item>
/// <item>recalcule les tailles <c>RIFF</c> et <c>data</c>, fausses dans un
/// fichier tronqué au cap RAM ou dans un WAV de flux ;</item>
/// <item>s'arrête sur une frame entière ;</item>
/// <item>en flottant 32 bits, remplace NaN et infinis par 0 et borne le reste
/// à [-1, 1] ;</item>
/// <item>reprend de l'original les chunks qui suivent les échantillons (LIST,
/// id3…) tant qu'ils sont bien formés, et laisse tomber le reste.</item>
/// </list>
/// </summary>
public static class WavExport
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
    public static long Length(FileBuffer buffer, WavFormat wav, WavExportKind kind) =>
        kind == WavExportKind.Raw ? buffer.Length : Repair(buffer, wav).Length;

    /// <summary>
    /// Écrit l'export dans <paramref name="destination"/>. Le buffer n'est pas
    /// verrouillé : à l'appelant d'empêcher toute passe pendant l'écriture.
    /// </summary>
    public static async Task WriteAsync(FileBuffer buffer, WavFormat wav, WavExportKind kind, Stream destination, CancellationToken ct = default)
    {
        if (kind == WavExportKind.Raw)
        {
            await buffer.WriteCurrentToAsync(destination, ct).ConfigureAwait(false);
            return;
        }

        var layout = Repair(buffer, wav);
        await destination.WriteAsync(layout.Header, ct).ConfigureAwait(false);

        if (IsFloat32(wav))
            await WriteSanitizedAsync(buffer, wav.DataOffset, layout.DataLength, destination, ct).ConfigureAwait(false);
        else
            await buffer.WriteCurrentToAsync(destination, wav.DataOffset, layout.DataLength, ct).ConfigureAwait(false);

        // pas de WriteByte : le corps d'une réponse Kestrel refuse les écritures synchrones
        if (layout.Pad) await destination.WriteAsync(new byte[1], ct).ConfigureAwait(false);
        await CopyAsync(buffer.Original, layout.TrailerStart, layout.TrailerLength, destination, ct).ConfigureAwait(false);
        if (layout.TrailerPadMissing) await destination.WriteAsync(new byte[1], ct).ConfigureAwait(false);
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

    /// <summary>
    /// Le plan du WAV réparé : en-tête corrigé, part de signal gardée, octet
    /// d'alignement, chunks de queue (recopiés de l'original, plus l'octet
    /// d'alignement qui leur manquait parfois tout au bout du fichier).
    /// </summary>
    private sealed record Layout(byte[] Header, long DataLength, bool Pad, long TrailerStart, long TrailerLength, bool TrailerPadMissing)
    {
        public long Length => Header.Length + DataLength + (Pad ? 1 : 0) + TrailerLength + (TrailerPadMissing ? 1 : 0);
    }

    private static Layout Repair(FileBuffer buffer, WavFormat wav)
    {
        var original = buffer.Original;

        // signal arrêté sur une frame entière : un fichier tronqué au cap peut couper un échantillon
        int blockAlign = Math.Max(1, wav.BitsPerSample / 8) * Math.Max(1, wav.Channels);
        long dataLength = wav.DataLength - wav.DataLength % blockAlign;
        bool pad = (dataLength & 1) != 0;

        // les chunks de queue commencent après le chunk "data" de l'original, octet d'alignement compris
        long tail = (long)wav.DataOffset + wav.DataLength + (wav.DataLength & 1);
        var (trailerLength, padMissing) = tail < original.Length ? WellFormedChunks(original, tail) : (0, false);

        // "RIFF" taille "WAVE" … "data" taille : tout ce qui précède les échantillons
        var header = new byte[(int)wav.DataOffset];
        original.Read(0, header);
        long total = header.Length + dataLength + (pad ? 1 : 0) + trailerLength + (padMissing ? 1 : 0);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4), (uint)(total - 8));
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan((int)wav.DataOffset - 4), (uint)dataLength);
        FixFactLength(header, (uint)(dataLength / blockAlign));

        return new Layout(header, dataLength, pad, tail, trailerLength, padMissing);
    }

    /// <summary>
    /// Le chunk <c>fact</c>, qu'écrivent ffmpeg et les DAW pour le flottant,
    /// donne le nombre de frames : celui du fichier d'origine, faux dans un
    /// fichier tronqué au cap, et que des lecteurs prennent pour la durée.
    /// Recalculé comme les tailles <c>RIFF</c> et <c>data</c> ; juste, il ne
    /// change pas.
    /// </summary>
    private static void FixFactLength(Span<byte> header, uint frames)
    {
        // les chunks entre "WAVE" et "data", dont l'en-tête est une copie
        int pos = 12;
        while (pos + 8 <= header.Length - 8)
        {
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(pos + 4, 4));
            if (header.Slice(pos, 4).SequenceEqual("fact"u8) && size >= 4 && pos + 12 <= header.Length - 8)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(pos + 8, 4), frames);
                return;
            }
            long next = pos + 8L + size + (size & 1);
            if (next > header.Length - 8) return;
            pos = (int)next;
        }
    }

    /// <summary>
    /// Les chunks complets en tête de <c>[start, fin)</c>, jusqu'au premier qui
    /// ne l'est pas : identifiant illisible (un tag ID3v1 collé derrière la
    /// racine, des octets quelconques) ou taille qui déborde. Seuls leurs
    /// en-têtes sont lus : leur longueur, et s'il leur manque l'octet
    /// d'alignement tout au bout du fichier.
    /// </summary>
    private static (long Length, bool PadMissing) WellFormedChunks(ByteView data, long start)
    {
        long length = data.Length - start;
        long end = 0;
        bool padMissing = false;
        Span<byte> header = stackalloc byte[8];
        while (end + 8 <= length)
        {
            data.Read(start + end, header);
            if (!IsFourCc(header[..4])) break;
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(4, 4));
            long next = end + 8L + size;
            if (next > length) break;
            end = next;
            if ((size & 1) != 0)
            {
                // l'octet d'alignement manque parfois tout au bout du fichier
                if (end < length) end++;
                else padMissing = true;
            }
        }
        return (end, padMissing);
    }

    /// <summary>Recopie une plage d'un état dans un flux, par morceaux d'1 Mio.</summary>
    private static async Task CopyAsync(ByteView source, long offset, long count, Stream destination, CancellationToken ct)
    {
        if (count <= 0) return;
        byte[] chunk = ArrayPool<byte>.Shared.Rent((int)Math.Min(ChunkSize, count));
        try
        {
            for (long done = 0; done < count;)
            {
                int n = (int)Math.Min(Math.Min(ChunkSize, chunk.Length), count - done);
                source.Read(offset + done, chunk.AsSpan(0, n));
                await destination.WriteAsync(chunk.AsMemory(0, n), ct).ConfigureAwait(false);
                done += n;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
        }
    }

    private static bool IsFourCc(ReadOnlySpan<byte> id)
    {
        foreach (byte b in id)
            if (b is < 0x20 or > 0x7E) return false;
        return true;
    }

    private static async Task WriteSanitizedAsync(FileBuffer buffer, long offset, long count, Stream destination, CancellationToken ct)
    {
        byte[] chunk = ArrayPool<byte>.Shared.Rent((int)Math.Min(ChunkSize, Math.Max(count, 1)));
        try
        {
            for (long done = 0; done < count;)
            {
                int n = (int)Math.Min(Math.Min(ChunkSize, chunk.Length), count - done);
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

    // hors de la méthode async : un Span n'y survit pas à un await
    private static void CopySanitized(FileBuffer buffer, long offset, Span<byte> chunk)
    {
        buffer.Current.Read(offset, chunk);
        SanitizeFloat32(chunk);
    }
}
