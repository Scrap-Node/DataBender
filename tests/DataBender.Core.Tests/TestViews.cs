using System.Runtime.InteropServices;
using DataGlitchCore.Core;

namespace DataBender.Core.Tests;

/// <summary>Des octets vus comme un état de fichier, et l'inverse : réservé aux tests.</summary>
internal static class TestViews
{
    public static ByteView View(this byte[] bytes) => FileBuffer.FromBytes("essai.wav", bytes).Original;

    public static byte[] ReadAll(this ByteView view)
    {
        var bytes = new byte[view.Length];
        view.Read(0, bytes);
        return bytes;
    }
}

/// <summary>Des passes écrites à la main, et ce qu'une passe écrit : réservé aux tests.</summary>
internal static class TestPasses
{
    /// <summary>Écrit <paramref name="bytes"/> à <paramref name="offset"/> dans l'état courant, comme une passe.</summary>
    public static void Write(this FileBuffer buffer, long offset, byte[] bytes)
    {
        var before = new byte[bytes.Length];
        buffer.Current.Read(offset, before);
        using var builder = buffer.BeginPass();
        builder.WriteDiff(offset, before, bytes, mergeGap: 0);
        new OperationJournal(buffer).Apply(builder.Build("test"));
    }

    /// <summary>Les plages d'une passe : leur offset, leurs octets d'avant et d'après.</summary>
    public static List<(long Offset, byte[] Old, byte[] New)> Writes(this DestructionBatch batch) =>
        batch.Runs().Select(r =>
        {
            var old = new byte[r.Length];
            var now = new byte[r.Length];
            batch.Before.Read(r.Start, old);
            batch.After.Read(r.Start, now);
            return (r.Start, old, now);
        }).ToList();
}

/// <summary>Des flottants comparés bit à bit : -0 n'est pas +0, et un NaN n'égale que le même NaN.</summary>
internal static class Bits
{
    public static bool Same(ReadOnlySpan<float> expected, ReadOnlySpan<float> actual) =>
        MemoryMarshal.AsBytes(expected).SequenceEqual(MemoryMarshal.AsBytes(actual));
}
