using DataBender.Core;
using DataGlitchCore.Core;

namespace DataBender.Server.Tests;

/// <summary>La mémoire des fichiers chargés : pas plus de trois, et oubliés quand on ne les touche plus.</summary>
public sealed class SessionStoreTests
{
    private sealed class ManualClock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public void Advance(TimeSpan by) => _ticks += by.Ticks;
    }

    /// <summary>Une session avec son dossier, le buffer tenu en mémoire.</summary>
    private static Session NewSession(SessionStore store)
    {
        var (id, dir) = store.Reserve();
        var buffer = FileBuffer.FromBytes("a.wav", new byte[64]);
        return new Session(id, dir, "a.wav", buffer, WavHeader.Unsupported(64), truncated: false, 200);
    }

    [Fact]
    public void Add_LetsTheLeastRecentlyUsedGoWhenFull()
    {
        var clock = new ManualClock();
        using var store = new SessionStore(clock);
        var sessions = new List<Session>();
        for (int i = 0; i < SessionStore.MaxSessions; i++)
        {
            sessions.Add(store.Add(NewSession(store)));
            clock.Advance(TimeSpan.FromSeconds(1));
        }

        // le premier redevient le plus récent : c'est le deuxième qui doit partir
        Assert.NotNull(store.Get(sessions[0].Id));
        clock.Advance(TimeSpan.FromSeconds(1));
        store.Add(NewSession(store));

        Assert.Equal(SessionStore.MaxSessions, store.Count);
        Assert.NotNull(store.Get(sessions[0].Id));
        Assert.Null(store.Get(sessions[1].Id));
    }

    [Fact]
    public void MakeRoom_LetsTheLeastRecentlyUsedGoBeforeTheNextLoad()
    {
        var clock = new ManualClock();
        using var store = new SessionStore(clock);
        var sessions = new List<Session>();
        for (int i = 0; i < SessionStore.MaxSessions; i++)
        {
            sessions.Add(store.Add(NewSession(store)));
            clock.Advance(TimeSpan.FromSeconds(1));
        }
        Assert.NotNull(store.Get(sessions[0].Id));

        // la place est faite avant le chargement : un de moins
        Assert.Equal(1, store.MakeRoom());
        Assert.Equal(SessionStore.MaxSessions - 1, store.Count);
        Assert.Null(store.Get(sessions[1].Id));

        // le fichier chargé prend la place libérée, sans en chasser un autre
        store.Add(NewSession(store));
        Assert.Equal(SessionStore.MaxSessions, store.Count);
        Assert.NotNull(store.Get(sessions[0].Id));
        Assert.NotNull(store.Get(sessions[2].Id));
    }

    [Fact]
    public void MakeRoom_KeepsEveryFileWhileThereIsRoom()
    {
        using var store = new SessionStore(new ManualClock());
        var kept = store.Add(NewSession(store));

        Assert.Equal(0, store.MakeRoom());
        Assert.NotNull(store.Get(kept.Id));
    }

    [Fact]
    public void Remove_DeletesTheSessionFolder_AndDisposeTheWholeRoot()
    {
        using var store = new SessionStore(new ManualClock());
        var session = store.Add(NewSession(store));
        File.WriteAllBytes(Path.Combine(session.Directory!, "source.wav"), [1, 2, 3]);

        Assert.True(store.Remove(session.Id));
        Assert.False(Directory.Exists(session.Directory));

        store.Add(NewSession(store));
        store.Dispose();
        Assert.False(Directory.Exists(store.Root));
    }

    [Fact]
    public async Task Remove_DoesNotWaitForARunningOperation_NorDeleteItsFolderUnderIt()
    {
        using var store = new SessionStore(new ManualClock());
        var session = store.Add(NewSession(store));
        File.WriteAllBytes(Path.Combine(session.Directory!, "source.wav"), [1, 2, 3]);
        Assert.True(await session.EnterAsync()); // une passe tient le verrou

        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.True(store.Remove(session.Id));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1), $"Remove a attendu {watch.Elapsed}");

        // oubliée tout de suite, mais la passe finit sur son dossier intact
        Assert.Null(store.Get(session.Id));
        Assert.False(session.Closed);
        Assert.True(File.Exists(Path.Combine(session.Directory!, "source.wav")));
        Assert.Equal(1, store.Closing);

        // une requête qui avait trouvé la session avant l'oubli attend son tour
        var late = session.EnterAsync();
        session.Exit(); // la passe rend le verrou : la session se ferme
        Assert.False(await late); // fermée entre-temps : la requête répondra 404

        await Eventually(() => !Directory.Exists(session.Directory) && store.Closing == 0);
        Assert.True(session.Closed);
    }

    [Fact]
    public async Task Dispose_WaitsForARunningOperation_BeforeDeletingTheRoot()
    {
        var store = new SessionStore(new ManualClock());
        var session = store.Add(NewSession(store));
        Assert.True(await session.EnterAsync());

        var disposing = Task.Run(store.Dispose);
        await Task.Delay(100);
        Assert.False(disposing.IsCompleted);
        Assert.True(Directory.Exists(session.Directory));

        session.Exit();
        await disposing;
        Assert.False(Directory.Exists(store.Root));
    }

    private static async Task Eventually(Func<bool> condition)
    {
        for (int i = 0; i < 200 && !condition(); i++) await Task.Delay(10);
        Assert.True(condition());
    }

    [Fact]
    public void Sweep_ForgetsOnlyIdleFiles()
    {
        var clock = new ManualClock();
        using var store = new SessionStore(clock);
        var idle = store.Add(NewSession(store));
        clock.Advance(SessionStore.IdleTimeout - TimeSpan.FromMinutes(1));
        var fresh = store.Add(NewSession(store));

        clock.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal(1, store.Sweep());
        Assert.Null(store.Get(idle.Id));
        Assert.NotNull(store.Get(fresh.Id));
    }
}
