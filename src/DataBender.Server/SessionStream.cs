using DataGlitchCore.Core;

namespace DataBender.Server;

/// <summary>
/// Un état du fichier servi en flux, chaque lecture sous le verrou de la
/// session : une passe n'écrit jamais pendant qu'un morceau part. Pour l'état
/// courant, le flux est lié à une version : si une passe, une annulation ou
/// un retour à l'original la change en route, la lecture suivante échoue
/// plutôt que de mêler deux états dans la même réponse.
/// </summary>
internal sealed class SessionStream(Session session, ByteView view, int? version) : Stream
{
    private readonly Stream _inner = view.OpenRead();

    public override bool CanRead => _inner.CanRead;
    public override bool CanSeek => _inner.CanSeek;
    public override bool CanWrite => false;
    public override long Length => _inner.Length;

    public override long Position
    {
        get => _inner.Position;
        set => _inner.Position = value;
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        if (!session.Enter()) throw Closed();
        try
        {
            EnsureVersion();
            return _inner.Read(buffer);
        }
        finally
        {
            session.Exit();
        }
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (!await session.EnterAsync(cancellationToken).ConfigureAwait(false)) throw Closed();
        try
        {
            EnsureVersion();
            return _inner.Read(buffer.Span);
        }
        finally
        {
            session.Exit();
        }
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);

    public override void Flush()
    {
    }

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing) _inner.Dispose();
        base.Dispose(disposing);
    }

    /// <summary>Le fichier a été oublié pendant l'écoute : la réponse s'interrompt, sans rien lire d'un buffer lâché.</summary>
    private static IOException Closed() => new("Ce fichier n'est plus chargé.");

    private void EnsureVersion()
    {
        if (version is int expected && session.Version != expected)
            throw new IOException($"L'audio détruit a changé pendant la lecture (version {expected}, maintenant {session.Version}).");
    }
}
