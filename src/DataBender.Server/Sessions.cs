using System.Collections.Concurrent;
using DataBender.Core;
using DataGlitchCore.Core;
using Microsoft.Extensions.Hosting;

namespace DataBender.Server;

/// <summary>
/// Un fichier chargé et tout ce qui le suit : sa copie sur disque, l'état
/// courant en segments, le journal des passes. Les requêtes d'un même
/// fichier passent une à une par <see cref="Gate"/> : une passe ne doit pas
/// écrire pendant qu'un rendu lit.
/// </summary>
public sealed class Session(string id, string? directory, string fileName, FileBuffer buffer, WavHeader header, bool truncated, int maxMb) : IDisposable
{
    public string Id { get; } = id;

    /// <summary>Le dossier de la session : la copie de l'upload, les segments. Null pour un fichier tenu en mémoire (tests).</summary>
    public string? Directory { get; } = directory;

    /// <summary>Le nom du fichier envoyé, pour l'affichage et l'export.</summary>
    public string FileName { get; } = fileName;

    public FileBuffer Buffer { get; } = buffer;
    public WavHeader Header { get; } = header;
    public WavFormat Wav => Header.Wav!;

    /// <summary>Le fichier dépassait la taille maximale et a été coupé à l'envoi.</summary>
    public bool Truncated { get; } = truncated;

    public int MaxMb { get; } = maxMb;
    public OperationJournal Journal { get; } = new(buffer);
    public SemaphoreSlim Gate { get; } = new(1, 1);

    /// <summary>Octets modifiés par les passes en vigueur.</summary>
    public long TotalChanged { get; set; }

    /// <summary>
    /// Avance à chaque changement de l'état courant : le front s'en sert pour
    /// savoir que l'audio détruit qu'il garde en cache est périmé.
    /// </summary>
    public int Version { get; set; }

    internal long LastUse { get; set; }

    /// <summary>Les enveloppes de l'original déjà rendues : il ne change jamais, inutile de les recalculer.</summary>
    public EnvelopeCache Originals { get; } = new();

    /// <summary>
    /// Fermée : le store l'a oubliée et son buffer est lâché. Une requête qui
    /// attendait le verrou ne doit plus toucher au buffer.
    /// </summary>
    public bool Closed { get; private set; }

    /// <summary>
    /// Prend le verrou. Faux si la session a été fermée pendant l'attente :
    /// le verrou est alors rendu, et la requête répond que le fichier n'est
    /// plus chargé.
    /// </summary>
    public async Task<bool> EnterAsync(CancellationToken ct = default)
    {
        await Gate.WaitAsync(ct).ConfigureAwait(false);
        if (!Closed) return true;
        Gate.Release();
        return false;
    }

    /// <inheritdoc cref="EnterAsync"/>
    public bool Enter()
    {
        Gate.Wait();
        if (!Closed) return true;
        Gate.Release();
        return false;
    }

    /// <summary>Rend le verrou pris par <see cref="EnterAsync"/> ou <see cref="Enter"/>.</summary>
    public void Exit() => Gate.Release();

    /// <summary>Ferme la session. L'appelant tient le verrou : aucune opération n'est en cours.</summary>
    internal void CloseLocked()
    {
        if (Closed) return;
        Closed = true;
        Originals.Clear();
        Buffer.Dispose();
    }

    /// <summary>Lâche les fichiers ouverts du buffer et les enveloppes gardées ; le dossier, lui, part avec le store.</summary>
    public void Dispose()
    {
        Originals.Clear();
        Buffer.Dispose();
    }
}

/// <summary>
/// Les fichiers chargés. Un fichier ne coûte plus sa taille en mémoire : sa
/// copie et ses passes sont dans un dossier, sous <see cref="Root"/>. On n'en
/// garde que quelques-uns, on oublie ceux qu'on ne touche plus, et leur
/// dossier part avec eux.
/// </summary>
public sealed class SessionStore(TimeProvider time) : IDisposable
{
    public const int MaxSessions = 3;
    public static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(30);

    private readonly ConcurrentDictionary<string, Session> _sessions = new();
    private readonly ConcurrentDictionary<Session, Task> _closing = new();
    private readonly Lock _evict = new();

    /// <summary>À l'arrêt, ce qu'on attend au plus les opérations encore en cours avant de supprimer le dossier de travail.</summary>
    internal static readonly TimeSpan ShutdownWait = TimeSpan.FromSeconds(10);

    /// <summary>Dossier de travail de ce process : un sous-dossier par fichier chargé.</summary>
    public string Root { get; } = Path.Combine(Path.GetTempPath(), "DataBender", Guid.NewGuid().ToString("N")[..12]);

    public int Count => _sessions.Count;

    /// <summary>Un dossier neuf pour le prochain fichier, et son identifiant.</summary>
    public (string Id, string Directory) Reserve()
    {
        string id = Guid.NewGuid().ToString("N");
        string dir = Path.Combine(Root, id);
        System.IO.Directory.CreateDirectory(dir);
        return (id, dir);
    }

    /// <summary>
    /// Fait de la place pour un fichier de plus, AVANT de le charger : si le
    /// store est plein, le moins récemment utilisé part tout de suite, dossier
    /// compris.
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
                if (oldest is null || !Remove(oldest.Id)) break;
                removed++;
            }
        }
        return removed;
    }

    public Session Add(Session session)
    {
        session.LastUse = time.GetTimestamp();
        lock (_evict)
        {
            // Plein malgré MakeRoom (deux chargements en même temps) : le moins
            // récemment utilisé laisse sa place
            while (_sessions.Count >= MaxSessions)
            {
                var oldest = _sessions.Values.MinBy(s => s.LastUse);
                if (oldest is null) break;
                Remove(oldest.Id);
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

    /// <summary>
    /// Oublie un fichier, sans attendre : il quitte le store tout de suite, et
    /// ses fichiers et son dossier partent dès qu'aucune opération ne les
    /// utilise plus. Une passe en cours finit donc sur son dossier intact.
    /// </summary>
    public bool Remove(string id)
    {
        if (!_sessions.TryRemove(id, out var session)) return false;
        Close(session);
        return true;
    }

    /// <summary>Les sessions oubliées qui attendent la fin d'une opération pour se fermer.</summary>
    internal int Closing => _closing.Count;

    /// <summary>Oublie les fichiers restés sans requête plus longtemps que <see cref="IdleTimeout"/>.</summary>
    public int Sweep()
    {
        int removed = 0;
        foreach (var session in _sessions.Values)
        {
            if (time.GetElapsedTime(session.LastUse) > IdleTimeout && Remove(session.Id))
                removed++;
        }
        return removed;
    }

    /// <summary>
    /// À l'arrêt de l'application, tout le dossier de travail part. Une
    /// opération encore en cours est attendue au plus <see cref="ShutdownWait"/> ;
    /// au-delà, le dossier de travail reste plutôt que d'être supprimé sous elle.
    /// </summary>
    public void Dispose()
    {
        foreach (var id in _sessions.Keys) Remove(id);
        var pending = _closing.Values.ToArray();
        if (pending.Length == 0 || Task.WaitAll(pending, ShutdownWait)) TryDelete(Root);
    }

    /// <summary>
    /// Ferme une session sortie du store. Libre, elle se ferme tout de suite.
    /// Occupée (une passe, un export, une écoute), elle se ferme quand
    /// l'opération rend le verrou : la requête qui l'a oubliée n'attend pas,
    /// et son dossier n'est jamais supprimé sous une opération en cours.
    /// </summary>
    private void Close(Session session)
    {
        if (session.Gate.Wait(0))
        {
            CloseLocked(session);
            return;
        }
        var later = CloseLaterAsync(session);
        _closing[session] = later;
        later.ContinueWith(_ => _closing.TryRemove(session, out Task? _), TaskScheduler.Default);
    }

    private static async Task CloseLaterAsync(Session session)
    {
        await session.Gate.WaitAsync().ConfigureAwait(false);
        CloseLocked(session);
    }

    /// <summary>Ferme une session dont on tient le verrou, le rend, puis supprime son dossier.</summary>
    private static void CloseLocked(Session session)
    {
        try
        {
            session.CloseLocked();
        }
        finally
        {
            // les requêtes qui attendaient le verrou le prennent à leur tour, voient la session fermée et répondent 404
            session.Gate.Release();
        }
        TryDelete(session.Directory);
    }

    /// <summary>Un dossier de travail, supprimé au mieux : sous Windows, un fichier encore ouvert l'en empêche.</summary>
    public static void TryDelete(string? path)
    {
        if (path is null) return;
        try
        {
            if (System.IO.Directory.Exists(path)) System.IO.Directory.Delete(path, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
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
