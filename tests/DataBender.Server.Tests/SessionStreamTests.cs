using DataBender.Core;
using DataGlitchCore.Core;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace DataBender.Server.Tests;

/// <summary>Le flux de l'écoute : lu sous le verrou, et lié à la version de l'état courant.</summary>
public sealed class SessionStreamTests
{
    private static Session NewSession(byte[] bytes) =>
        new(Guid.NewGuid().ToString("N"), null, "a.wav", FileBuffer.FromBytes("a.wav", bytes), WavHeader.Unsupported(bytes.Length), truncated: false, 200);

    [Fact]
    public void Stream_StopsWhenTheStateChangesUnderIt()
    {
        var bytes = Enumerable.Range(0, 64).Select(i => (byte)i).ToArray();
        var session = NewSession(bytes);
        using var stream = new SessionStream(session, session.Buffer.Current, session.Version);
        var chunk = new byte[16];

        Assert.Equal(16, stream.Read(chunk, 0, 16));
        session.Version++; // une passe est passée
        Assert.Throws<IOException>(() => stream.Read(chunk, 0, 16));
    }

    [Fact]
    public async Task Stream_WaitsForTheSessionLock()
    {
        var session = NewSession(new byte[64]);
        using var stream = new SessionStream(session, session.Buffer.Original, version: null);

        await session.Gate.WaitAsync();
        var read = stream.ReadAsync(new byte[8]).AsTask();
        await Task.Delay(50);
        Assert.False(read.IsCompleted); // une passe tient le verrou : la lecture attend

        session.Gate.Release();
        Assert.Equal(8, await read);
    }

    [Fact]
    public void Stream_StopsCleanlyOnceTheFileIsForgotten()
    {
        var session = NewSession(new byte[64]);
        using var stream = new SessionStream(session, session.Buffer.Original, version: null);
        Assert.True(session.Enter());
        session.CloseLocked();
        session.Exit();

        // pas de lecture dans un buffer lâché : l'écoute s'interrompt
        var error = Assert.Throws<IOException>(() => stream.Read(new byte[8], 0, 8));
        Assert.Contains("plus chargé", error.Message);
    }

    [Fact]
    public async Task Audio_OfAFileForgottenBeforeTheFirstRead_Is404()
    {
        // le fichier est oublié entre la prise de version et la première lecture du flux
        var session = NewSession(new byte[64]);
        var stream = new SessionStream(session, session.Buffer.Original, version: null);
        Assert.True(session.Enter());
        session.CloseLocked();
        session.Exit();

        var context = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection().AddLogging().AddProblemDetails().BuildServiceProvider(),
        };
        context.Response.Body = new MemoryStream();
        var result = new DataBenderApi.AudioResult(Results.Stream(stream, "audio/wav", enableRangeProcessing: true), session);
        await result.ExecuteAsync(context);

        Assert.Equal(StatusCodes.Status404NotFound, context.Response.StatusCode);
    }

    [Fact]
    public void Stream_IsSeekable_ForRangeRequests()
    {
        var bytes = Enumerable.Range(0, 64).Select(i => (byte)i).ToArray();
        var session = NewSession(bytes);
        using var stream = new SessionStream(session, session.Buffer.Original, version: null);

        Assert.True(stream.CanSeek);
        Assert.Equal(64, stream.Length);
        stream.Seek(40, SeekOrigin.Begin);
        var tail = new byte[30];
        Assert.Equal(24, stream.Read(tail, 0, 30));
        Assert.Equal(bytes[40..], tail[..24]);
    }
}
