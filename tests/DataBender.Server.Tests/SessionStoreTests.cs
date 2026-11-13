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

    private static (FileBuffer, WavHeader) File()
    {
        var buffer = FileBuffer.FromBytes("a.wav", new byte[64]);
        return (buffer, WavHeader.Unsupported(64));
    }

    [Fact]
    public void Add_LetsTheLeastRecentlyUsedGoWhenFull()
    {
        var clock = new ManualClock();
        var store = new SessionStore(clock);
        var sessions = new List<Session>();
        for (int i = 0; i < SessionStore.MaxSessions; i++)
        {
            var (buffer, header) = File();
            sessions.Add(store.Add(buffer, header, 200));
            clock.Advance(TimeSpan.FromSeconds(1));
        }

        // le premier redevient le plus récent : c'est le deuxième qui doit partir
        Assert.NotNull(store.Get(sessions[0].Id));
        clock.Advance(TimeSpan.FromSeconds(1));
        var (b, h) = File();
        store.Add(b, h, 200);

        Assert.Equal(SessionStore.MaxSessions, store.Count);
        Assert.NotNull(store.Get(sessions[0].Id));
        Assert.Null(store.Get(sessions[1].Id));
    }

    [Fact]
    public void MakeRoom_LetsTheLeastRecentlyUsedGoBeforeTheNextLoad()
    {
        var clock = new ManualClock();
        var store = new SessionStore(clock);
        var sessions = new List<Session>();
        for (int i = 0; i < SessionStore.MaxSessions; i++)
        {
            var (buffer, header) = File();
            sessions.Add(store.Add(buffer, header, 200));
            clock.Advance(TimeSpan.FromSeconds(1));
        }
        Assert.NotNull(store.Get(sessions[0].Id));

        // la place est faite avant le chargement : un de moins
        Assert.Equal(1, store.MakeRoom());
        Assert.Equal(SessionStore.MaxSessions - 1, store.Count);
        Assert.Null(store.Get(sessions[1].Id));

        // le fichier chargé prend la place libérée, sans en chasser un autre
        var (b, h) = File();
        store.Add(b, h, 200);
        Assert.Equal(SessionStore.MaxSessions, store.Count);
        Assert.NotNull(store.Get(sessions[0].Id));
        Assert.NotNull(store.Get(sessions[2].Id));
    }

    [Fact]
    public void MakeRoom_KeepsEveryFileWhileThereIsRoom()
    {
        var store = new SessionStore(new ManualClock());
        var (b, h) = File();
        var kept = store.Add(b, h, 200);

        Assert.Equal(0, store.MakeRoom());
        Assert.NotNull(store.Get(kept.Id));
    }

    [Fact]
    public void Sweep_ForgetsOnlyIdleFiles()
    {
        var clock = new ManualClock();
        var store = new SessionStore(clock);
        var (b1, h1) = File();
        var idle = store.Add(b1, h1, 200);
        clock.Advance(SessionStore.IdleTimeout - TimeSpan.FromMinutes(1));
        var (b2, h2) = File();
        var fresh = store.Add(b2, h2, 200);

        clock.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal(1, store.Sweep());
        Assert.Null(store.Get(idle.Id));
        Assert.NotNull(store.Get(fresh.Id));
    }
}
