using System.Buffers;
using DataGlitchCore.Core;

namespace DataBender.Core;

/// <summary>
/// Lit une suite de frames PCM d'une <see cref="ByteView"/> par fenêtres d'à
/// peu près 1 Mio, toujours coupées sur une frame entière : un parcours du
/// signal, même sur un fichier entier, ne tient jamais plus d'une fenêtre en
/// mémoire.
/// </summary>
internal sealed class FrameWindow : IDisposable
{
    private const int TargetBytes = 1024 * 1024;

    private readonly ByteView _view;
    private readonly long _firstByte;
    private readonly int _frameSize;
    private readonly long _frames;
    private readonly int _capacity;
    private byte[]? _buffer;
    private long _start;
    private int _count;

    /// <param name="view">L'état lu.</param>
    /// <param name="firstByte">Offset, dans la vue, de la frame 0 de la suite.</param>
    /// <param name="frames">Nombre de frames de la suite.</param>
    /// <param name="frameSize">Taille d'une frame, en octets.</param>
    public FrameWindow(ByteView view, long firstByte, long frames, int frameSize)
    {
        _view = view;
        _firstByte = firstByte;
        _frames = frames;
        _frameSize = Math.Max(1, frameSize);
        _capacity = Math.Max(1, TargetBytes / _frameSize);
        _buffer = ArrayPool<byte>.Shared.Rent(_capacity * _frameSize);
    }

    /// <summary>
    /// Les octets des frames à partir de <paramref name="frame"/> : au plus
    /// <paramref name="max"/> frames, au moins une. <paramref name="count"/>
    /// dit combien.
    /// </summary>
    public ReadOnlySpan<byte> From(long frame, long max, out int count)
    {
        var buffer = _buffer ?? throw new ObjectDisposedException(nameof(FrameWindow));
        if (frame < _start || frame >= _start + _count)
        {
            int n = (int)Math.Min(_capacity, _frames - frame);
            _view.Read(_firstByte + frame * _frameSize, buffer.AsSpan(0, n * _frameSize));
            _start = frame;
            _count = n;
        }
        count = (int)Math.Min(max, _start + _count - frame);
        return buffer.AsSpan((int)(frame - _start) * _frameSize, count * _frameSize);
    }

    /// <summary>Exactement <paramref name="count"/> frames à partir de <paramref name="frame"/>, la fenêtre rechargée là s'il le faut.</summary>
    public ReadOnlySpan<byte> Exactly(long frame, int count)
    {
        var buffer = _buffer ?? throw new ObjectDisposedException(nameof(FrameWindow));
        if (count > _capacity) throw new ArgumentOutOfRangeException(nameof(count), "Plus de frames que la fenêtre n'en tient.");
        if (frame < _start || frame + count > _start + _count)
        {
            int n = (int)Math.Min(_capacity, _frames - frame);
            _view.Read(_firstByte + frame * _frameSize, buffer.AsSpan(0, n * _frameSize));
            _start = frame;
            _count = n;
        }
        return buffer.AsSpan((int)(frame - _start) * _frameSize, count * _frameSize);
    }

    public void Dispose()
    {
        if (_buffer is null) return;
        ArrayPool<byte>.Shared.Return(_buffer);
        _buffer = null;
    }
}
