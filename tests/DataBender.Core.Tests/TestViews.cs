using DataGlitchCore.Core;

namespace DataBender.Core.Tests;

/// <summary>Des octets vus comme un état de fichier, et l'inverse : réservé aux tests.</summary>
internal static class TestViews
{
    public static ByteView View(this byte[] bytes) => FileBuffer.FromBytes("essai.wav", bytes).OriginalView;

    public static byte[] ReadAll(this ByteView view)
    {
        var bytes = new byte[view.Length];
        view.Read(0, bytes);
        return bytes;
    }
}
