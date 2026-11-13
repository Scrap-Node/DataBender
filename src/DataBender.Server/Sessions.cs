using System.Collections.Concurrent;
using DataBender.Core;
using DataGlitchCore.Core;
using Microsoft.Extensions.Hosting;

namespace DataBender.Server;

/// <summary>
/// Un fichier chargé et tout ce qui le suit : l'original, l'état courant, le
/// journal des passes. Les requêtes d'un même fichier passent une à une par
/// <see cref="Gate"/> : une passe ne doit pas écrire pendant qu'un rendu lit.
/// </summary>
public sealed class Session(FileBuffer buffer, WavHeader header, int maxMb)
{
    public string Id { get; } = Guid.NewGuid().ToString("N");
    public FileBuffer Buffer { get; } = buffer;
    public WavHeader Header { get; } = header;
    public WavFormat Wav => Header.Wav!;
    public int MaxMb { get; } = maxMb;
    public OperationJournal Journal { get; } = new(buffer);
    public SemaphoreSlim Gate { get; } = new(1, 1);

    /// <summary>Octets modifiés par les passes en vigueur.</summary>
    public int TotalChanged { get; set; }

    /// <summary>
    /// Avance à chaque changement de l'état courant : le front s'en sert pour
    /// savoir que l'audio détruit qu'il garde en cache est périmé.
    /// </summary>
    public int Version { get; set; }

    internal long LastUse { get; set; }
}

/// <summary>
/// Les fichiers chargés. Un fichier coûte deux fois sa taille en mémoire
/// (original et état courant) : on n'en garde que quelques-uns, et on oublie
/// ceux qu'on ne touche plus.
/// </summary>
public sealed class SessionStore(TimeProvider time)
{
    public const int MaxSessions = 3;
    public static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(30);

    private readonly ConcurrentDictionary<string, Session> _sessions = new();
    private readonly Lock _evict = new();

    public int Count => _sessions.Count;

    /// <summary>
    /// Fait de la place pour un fichier de plus, AVANT de le charger : si le
    /// store est plein, le moins récemment utilisé part tout de suite, et la
    /// mémoire qu'il tenait est rendue au système avant la nouvelle
    /// allocation. Sans ça, l'éviction n'avait lieu qu'à l'ajout, une fois le
    /// nouveau fichier en mémoire à côté des trois autres.
    /// </summary>
    /// <returns>Le nombre de fichiers oubliés.</returns>
    public int MakeRoom()
    {
        int removed = 0;
        lock (_evict)
        {
            while (_sessions.Count >= MaxSessions)
            {
                var oldest = _sessions.Values.MinBy(s => s.LastUse);
                if (oldest is null || !_sessions.TryRemove(oldest.Id, out _)) break;
                removed++;
            }
        }
        // Un buffer, c'est deux tableaux de la taille du fichier, sur le tas des
        // gros objets : sans collecte complète, ils restent alloués pendant que
        // le suivant se charge. Une fois par chargement, au plus.
        if (removed > 0) GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true);
        return removed;
    }

    public Session Add(FileBuffer buffer, WavHeader header, int maxMb)
    {
        var session = new Session(buffer, header, maxMb) { LastUse = time.GetTimestamp() };
        lock (_evict)
        {
            // Plein malgré MakeRoom (deux chargements en même temps) : le moins
            // récemment utilisé laisse sa place
            while (_sessions.Count >= MaxSessions)
            {
                var oldest = _sessions.Values.MinBy(s => s.LastUse);
                if (oldest is null) break;
                _sessions.TryRemove(oldest.Id, out _);
            }
            _sessions[session.Id] = session;
        }
        return session;
    }

    public Session? Get(string id)
    {
        if (!_sessions.TryGetValue(id, out var session)) return null;
        session.LastUse = time.GetTimestamp();
        return session;
    }

    public bool Remove(string id) => _sessions.TryRemove(id, out _);

    /// <summary>Oublie les fichiers restés sans requête plus longtemps que <see cref="IdleTimeout"/>.</summary>
    public int Sweep()
    {
        int removed = 0;
        foreach (var session in _sessions.Values)
        {
            if (time.GetElapsedTime(session.LastUse) > IdleTimeout && _sessions.TryRemove(session.Id, out _))
                removed++;
        }
        return removed;
    }
}

/// <summary>Passe le balai toutes les cinq minutes.</summary>
internal sealed class SessionSweeper(SessionStore store) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(5));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken)) store.Sweep();
        }
        catch (OperationCanceledException)
        {
            // arrêt de l'hôte
        }
    }
}
