using DataBender.Core;
using DataGlitchCore.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Net.Http.Headers;

namespace DataBender.Server;

/// <summary>
/// L'API du front. Tout ce qui touche aux octets reste ici, en .NET, avec le
/// moteur partagé : le front ne reçoit que ce qu'il faut pour dessiner et
/// écouter.
/// </summary>
internal static class DataBenderApi
{
    // Résolution des rendus, celle que dessinait l'interface Blazor
    internal const int Buckets = 1600;
    internal const int OverviewBuckets = 420;
    internal const int SpectroColumns = 480;
    internal const int SpectroRows = 128;

    private const long Mb = 1024L * 1024L;

    /// <summary>La taille maximale proposée par défaut au chargement, en Mo.</summary>
    internal const int DefaultMaxMb = 200;

    /// <summary>
    /// Le plafond du format : les tailles d'un WAV RIFF tiennent sur 32 bits,
    /// soit 4 Gio en-tête compris, ramenés au multiple de 50 immédiatement
    /// inférieur pour tomber pile sur un cran du curseur. Le buffer, lui, ne
    /// plafonne plus rien : le fichier reste sur disque.
    /// </summary>
    internal const int MaxMbCeiling = 4050;

    public static void MapDataBenderApi(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/api");

        api.MapGet("/limits", () => new LimitsDto(DefaultMaxMb, MaxMbCeiling));
        api.MapGet("/host", ([FromServices] ISaveFileDialog? dialog) => new HostDto(dialog is not null));

        // Un WAV peut peser jusqu'au cap, bien au-delà des 30 Mo de Kestrel par défaut
        api.MapPost("/files", LoadAsync).WithMetadata(new DisableRequestSizeLimitAttribute());

        var file = api.MapGroup("/files/{id}");
        file.MapGet("/view", ViewAsync);
        file.MapPost("/passes", PassAsync);
        file.MapPost("/undo", (string id, SessionStore store, CancellationToken ct) => StepAsync(id, store, ct, Undo));
        file.MapPost("/redo", (string id, SessionStore store, CancellationToken ct) => StepAsync(id, store, ct, Redo));
        file.MapPost("/reset", (string id, SessionStore store, CancellationToken ct) => StepAsync(id, store, ct, Reset));
        file.MapGet("/audio/{kind}", AudioAsync);
        file.MapGet("/export", ExportAsync);
        file.MapPost("/export/save", SaveAsync);
        file.MapDelete("", (string id, SessionStore store) => store.Remove(id) ? Results.NoContent() : Gone());
    }

    // ---------- chargement ----------

    /// <summary>
    /// Corps = les octets du fichier, déjà coupés au cap par le navigateur ;
    /// <c>X-File-Size</c> = sa taille réelle, pour savoir s'il a été tronqué.
    /// Le corps est copié dans le dossier de la session, sans passer en entier
    /// par la mémoire (spec du buffer de DataGlitchCore, §10.1), puis ouvert.
    /// </summary>
    private static async Task<IResult> LoadAsync(HttpRequest request, SessionStore store, int? maxMb, CancellationToken ct)
    {
        string name = Uri.UnescapeDataString(request.Headers["X-File-Name"].ToString());
        if (string.IsNullOrWhiteSpace(name)) name = "sans-titre.wav";
        long? size = long.TryParse(request.Headers["X-File-Size"], out long declared) ? declared : request.ContentLength;
        int mb = Math.Clamp(maxMb ?? DefaultMaxMb, 1, MaxMbCeiling);

        // la place se fait avant de copier le corps, pas après
        store.MakeRoom();
        var (id, dir) = store.Reserve();

        FileBuffer? buffer = null;
        Session session;
        WavHeader header;
        try
        {
            string path = Path.Combine(dir, "source.wav");
            var copy = await SourceFile.CopyAsync(request.Body, path, mb * Mb, ct);
            bool truncated = copy.Truncated || size > copy.Length;
            buffer = FileBuffer.Open(path, dir);

            header = MediaProbe.Probe(buffer.Original);
            if (header.Wav is null)
            {
                buffer.Dispose();
                SessionStore.TryDelete(dir);
                return Refused("Seul le WAV PCM est supporté. Ce fichier n'a pas pu être lu comme tel.");
            }
            session = store.Add(new Session(id, dir, name, buffer, header, truncated, mb));
        }
        catch (Exception ex)
        {
            buffer?.Dispose();
            SessionStore.TryDelete(dir);
            if (ex is OperationCanceledException) throw;
            return Refused($"Chargement impossible : {ex.Message}");
        }

        var w = session.Wav;
        var overview = Waveform.Extract(session.Buffer.Original, w, OverviewBuckets, ViewWindow.Full);
        var dto = new FileDto(
            session.Id,
            session.FileName,
            session.Buffer.Length,
            session.Truncated,
            mb,
            new FormatDto(w.SampleRate, w.Channels, w.BitsPerSample),
            header.Duration?.TotalSeconds ?? 0,
            header.PayloadStart,
            FrequencyScale.Nyquist(w),
            MinViewSpan(w),
            new WaveDto(overview.Min, overview.Max),
            History(session));
        return Results.Created($"/api/files/{session.Id}", dto);
    }

    /// <summary>Fenêtre minimale : sous ~64 frames, il n'y a plus rien à voir.</summary>
    private static double MinViewSpan(WavFormat w)
    {
        long frames = PcmCodec.FrameCount(w.DataLength, w);
        return frames > 0 ? Math.Max(ViewWindow.DefaultMinSpan, 64.0 / frames) : ViewWindow.DefaultMinSpan;
    }

    // ---------- rendu ----------

    /// <summary>
    /// Les rendus d'une fenêtre, lus d'un seul passage (<see cref="ViewRender"/>).
    /// Une vue que le front abandonne (le zoom est allé plus loin) s'arrête
    /// en route : elle ne tient plus le verrou pour rien.
    /// </summary>
    private static async Task<IResult> ViewAsync(string id, double? start, double? end, SessionStore store, CancellationToken ct)
    {
        if (start is double a && !double.IsFinite(a) || end is double b && !double.IsFinite(b)) return BadView();
        if (store.Get(id) is not { } s) return Gone();
        var view = new ViewWindow(start ?? 0, end ?? 1);

        if (!await s.EnterAsync(ct)) return Gone();
        try
        {
            var r = ViewRender.Render(s.Buffer, s.Journal, s.Wav, view, Buckets, SpectroColumns, SpectroRows, s.Originals, ct);
            return Results.Ok(new ViewDto(
                view.Start,
                view.End,
                new WaveDto(r.Original.Min, r.Original.Max),
                new WaveDto(r.Current.Min, r.Current.Max),
                r.Diff,
                new SpectroDto(r.Spectro.Cells, r.Spectro.Columns, r.Spectro.Rows)));
        }
        finally
        {
            s.Exit();
        }
    }

    // ---------- destruction ----------

    private static async Task<IResult> PassAsync(string id, PassRequest req, SessionStore store, CancellationToken ct)
    {
        if (store.Get(id) is not { } s) return Gone();

        if (!await s.EnterAsync(ct)) return Gone();
        try
        {
            var options = new DestructionOptions
            {
                Operator = req.Operator,
                Density = Math.Clamp(req.Density, 0, 1),
                BlockSize = Math.Clamp(req.BlockSize, 1, 4096),
                Seed = req.Seed,
                ProtectHeader = req.ProtectHeader,
                XorMask = (byte)Math.Clamp(req.XorMask, 0, 255),
                FixedValue = (byte)Math.Clamp(req.FixedValue, 0, 255),
                BitRotate = Math.Clamp(req.BitRotate, 1, 7),
                MaxShiftBlocks = Math.Clamp(req.MaxShiftBlocks, 1, 64),
            };

            // poignées en fractions du signal, moteur en fractions du fichier
            double lo = Math.Clamp(Math.Min(req.RegionStart, req.RegionEnd), 0, 1);
            double hi = Math.Clamp(Math.Max(req.RegionStart, req.RegionEnd), 0, 1);
            (options.RegionStart, options.RegionEnd) = s.Header.ToFileRegion(lo, hi, s.Buffer.Length, options.ProtectHeader);

            var band = new BandSelection
            {
                LowHz = Math.Min(req.BandLowHz, req.BandHighHz),
                HighHz = Math.Max(req.BandLowHz, req.BandHighHz),
            };

            // une passe sans écriture n'est pas appliquée : using supprime alors son segment
            DestructionBatch built;
            try
            {
                built = AudioDestruction.BuildBatch(s.Buffer, options, band, s.Header, s.Journal);
            }
            catch (DiskBudgetExceededException ex)
            {
                return PassRefused(ex.Message);
            }
            using var batch = built;
            if (batch.EditCount == 0)
                return Results.Ok(new PassResult(false, null, 0, 0, null, 0, 0, History(s)));

            try
            {
                // au-delà de 20 passes, les plus anciennes fusionnent ici (spec §7)
                s.Journal.Apply(batch);
            }
            catch (IOException ex)
            {
                // la fusion a échoué : la passe est abandonnée, rien n'a changé
                return Results.Problem(detail: ex.Message, statusCode: StatusCodes.Status500InternalServerError, title: "Passe abandonnée");
            }
            s.TotalChanged += batch.BytesChanged;
            s.Version++;

            // se replacer juste avant le premier octet détruit, pour entendre la transition
            var w = s.Wav;
            double total = s.Header.Duration?.TotalSeconds ?? 0;
            double preRoll = Math.Max(0, req.PreRollSeconds);
            var (loopStart, loopEnd) = Playback.LoopFraction(w, batch.FirstOffset, batch.LastOffset, preRoll, total);

            return Results.Ok(new PassResult(
                true,
                batch.Label,
                batch.EditCount,
                batch.BytesChanged,
                new RangeDto(loopStart, loopEnd),
                Playback.PreRollFraction(w, batch.FirstOffset, preRoll, total),
                Playback.PreRollPosition(w, batch.FirstOffset, preRoll),
                History(s)));
        }
        finally
        {
            s.Exit();
        }
    }

    private static string? Undo(Session s)
    {
        if (s.Journal.Undo() is not { } batch) return null;
        s.TotalChanged -= batch.BytesChanged;
        return batch.Label;
    }

    private static string? Redo(Session s)
    {
        if (s.Journal.Redo() is not { } batch) return null;
        s.TotalChanged += batch.BytesChanged;
        return batch.Label;
    }

    /// <summary>Retour à l'original : vide aussi l'historique, rétablir compris.</summary>
    private static string? Reset(Session s)
    {
        // des passes fusionnées (spec §7) ne s'annulent plus, mais le retour à l'original les efface
        bool bytesChange = s.Journal.CanUndo || s.Journal.MergedPasses > 0;
        s.Journal.ResetAll();
        s.TotalChanged = 0;
        return bytesChange ? "Original" : null;
    }

    private static async Task<IResult> StepAsync(string id, SessionStore store, CancellationToken ct, Func<Session, string?> step)
    {
        if (store.Get(id) is not { } s) return Gone();

        if (!await s.EnterAsync(ct)) return Gone();
        try
        {
            string? label = step(s);
            if (label is not null) s.Version++;
            return Results.Ok(new StepResult(label is not null, label, History(s)));
        }
        finally
        {
            s.Exit();
        }
    }

    /// <summary>
    /// Part du signal modifiée, sur le fichier entier, exacte : le journal la
    /// tient tranche par tranche, et ne compare que les bords (§6.3). Elle ne
    /// relit plus tout le signal à chaque passe ou annulation.
    /// </summary>
    private static HistoryDto History(Session s)
    {
        var w = s.Wav;
        long changed = s.Journal.ChangedBytes(w.DataOffset, w.DataLength);
        // même calcul qu'avant, en simple précision, pour afficher le même pourcentage
        double pct = w.DataLength > 0 ? (float)changed / w.DataLength * 100.0 : 0;
        return new HistoryDto(s.Journal.History.Count, s.Journal.CanUndo, s.Journal.CanRedo, s.TotalChanged, pct, s.Version, s.Journal.MergedPasses);
    }

    // ---------- écoute et export ----------

    /// <summary>
    /// Le WAV, original ou détruit, servi en flux avec requêtes de plage : le
    /// lecteur du front n'en demande que ce qu'il joue, sans copie complète ni
    /// ici, ni dans la WebView. Chaque morceau est lu sous le verrou.
    ///
    /// Le détruit change à chaque passe : <c>v</c> est la version que le front
    /// connaît (<see cref="HistoryDto.Version"/>). Périmée, la requête reçoit un
    /// 409 et le front recharge son lecteur. L'original ne change jamais.
    /// </summary>
    private static async Task<IResult> AudioAsync(string id, string kind, int? v, HttpResponse response, SessionStore store, CancellationToken ct)
    {
        if (store.Get(id) is not { } s) return Gone();
        if (kind is not ("original" or "current")) return Results.NotFound();

        int version;
        if (!await s.EnterAsync(ct)) return Gone();
        try
        {
            version = s.Version;
        }
        finally
        {
            s.Exit();
        }

        SessionStream stream;
        EntityTagHeaderValue tag;
        if (kind == "original")
        {
            stream = new SessionStream(s, s.Buffer.Original, version: null);
            tag = new EntityTagHeaderValue("\"original\"");
        }
        else
        {
            if (v is int asked && asked != version) return StaleAudio();
            stream = new SessionStream(s, s.Buffer.Current, version);
            tag = new EntityTagHeaderValue($"\"v{version}\"");
        }

        response.Headers.CacheControl = "no-store";
        return new AudioResult(Results.Stream(stream, "audio/wav", entityTag: tag, enableRangeProcessing: true), s);
    }

    /// <summary>
    /// Le flux de l'écoute, lu une fois le verrou rendu : si le fichier est
    /// oublié entre-temps (DELETE, éviction), sa première lecture échoue. Tant
    /// que la réponse n'a pas commencé, c'est un 404, comme ailleurs dans
    /// l'API, et non une erreur 500 ; commencée, elle s'interrompt.
    /// </summary>
    internal sealed class AudioResult(IResult inner, Session session) : IResult
    {
        public async Task ExecuteAsync(HttpContext context)
        {
            try
            {
                await inner.ExecuteAsync(context);
            }
            catch (IOException) when (session.Closed && !context.Response.HasStarted)
            {
                context.Response.Clear();
                await Gone().ExecuteAsync(context);
            }
        }
    }

    private static readonly SaveFileType WavType = new("Audio WAV", ".wav");

    /// <summary>
    /// L'export, écrit en flux dans la réponse : ni copie du buffer, ni Blob
    /// côté front. Le navigateur le télécharge lui-même, sous le nom donné par
    /// Content-Disposition. <c>format</c> : <c>repaired</c> (défaut) ou <c>raw</c>.
    /// </summary>
    private static async Task<IResult> ExportAsync(string id, string? format, HttpResponse response, SessionStore store, CancellationToken ct)
    {
        if (store.Get(id) is not { } s) return Gone();
        if (!TryParseExport(format, out var kind)) return UnknownExport(format);

        if (!await s.EnterAsync(ct)) return Gone();
        try
        {
            var disposition = new ContentDispositionHeaderValue("attachment");
            disposition.SetHttpFileName(WavExport.FileName(s.FileName, kind));
            response.ContentType = "audio/wav";
            response.ContentLength = WavExport.Length(s.Buffer, s.Wav, kind);
            response.Headers.ContentDisposition = disposition.ToString();
            response.Headers.CacheControl = "no-store";
            await WavExport.WriteAsync(s.Buffer, s.Wav, kind, response.Body, ct);
            return Results.Empty;
        }
        finally
        {
            s.Exit();
        }
    }

    /// <summary>
    /// « Enregistrer sous », dans l'application native : le serveur demande où
    /// enregistrer, puis écrit lui-même le fichier, tout ou rien. Le dialogue
    /// s'ouvre avant de prendre le verrou : le fichier ne reste pas bloqué
    /// pendant que l'utilisateur choisit.
    /// </summary>
    private static async Task<IResult> SaveAsync(
        string id, string? format, SessionStore store, [FromServices] ISaveFileDialog? dialog, CancellationToken ct)
    {
        if (dialog is null) return NoSaveDialog();
        if (store.Get(id) is not { } s) return Gone();
        if (!TryParseExport(format, out var kind)) return UnknownExport(format);

        string? chosen = await dialog.AskAsync(WavExport.FileName(s.FileName, kind), WavType, ct);
        if (chosen is null) return Results.Ok(new SavedDto(false, null, null));
        string path = WavType.Complete(chosen);

        if (!await s.EnterAsync(ct)) return Gone();
        try
        {
            await ExportFile.WriteAsync(path, (stream, c) => WavExport.WriteAsync(s.Buffer, s.Wav, kind, stream, c), ct);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Results.Problem(
                detail: $"Enregistrement impossible : {ex.Message}",
                statusCode: StatusCodes.Status500InternalServerError,
                title: "Export impossible");
        }
        finally
        {
            s.Exit();
        }

        return Results.Ok(new SavedDto(true, Path.GetFileName(path), path));
    }

    private static bool TryParseExport(string? format, out WavExportKind kind)
    {
        switch (format)
        {
            case null or "" or "repaired":
                kind = WavExportKind.Repaired;
                return true;
            case "raw":
                kind = WavExportKind.Raw;
                return true;
            default:
                kind = default;
                return false;
        }
    }

    // ---------- erreurs ----------

    private static IResult UnknownExport(string? format) =>
        Results.Problem(
            detail: $"Format d'export inconnu : « {format} ». Formats possibles : repaired, raw.",
            statusCode: StatusCodes.Status400BadRequest,
            title: "Export refusé");

    private static IResult NoSaveDialog() =>
        Results.Problem(
            detail: "« Enregistrer sous » n'existe que dans l'application : la version web télécharge l'export.",
            statusCode: StatusCodes.Status404NotFound,
            title: "Indisponible");

    private static IResult PassRefused(string detail) =>
        Results.Problem(detail: detail, statusCode: StatusCodes.Status507InsufficientStorage, title: "Passe refusée");

    private static IResult Refused(string detail) =>
        Results.Problem(detail: detail, statusCode: StatusCodes.Status400BadRequest, title: "Fichier refusé");

    private static IResult StaleAudio() =>
        Results.Problem(
            detail: "L'audio détruit a changé depuis : recharge le lecteur.",
            statusCode: StatusCodes.Status409Conflict,
            title: "Audio périmé");

    private static IResult BadView() =>
        Results.Problem(
            detail: "La fenêtre demandée doit être bornée par deux nombres finis.",
            statusCode: StatusCodes.Status400BadRequest,
            title: "Vue refusée");

    private static IResult Gone() =>
        Results.Problem(
            detail: "Ce fichier n'est plus chargé : recharge-le.",
            statusCode: StatusCodes.Status404NotFound,
            title: "Fichier introuvable");
}
