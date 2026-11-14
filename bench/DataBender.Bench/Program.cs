using System.Buffers.Binary;
using System.Globalization;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using DataBender.Bench;
using DataBender.Server;
using DataGlitchCore.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

// Banc de mesure de DataBender (spec dataglitchcore-buffer, §13.3). Hors CI.
//
//   dotnet run -c Release -p:SkipWebBuild=true --project bench/DataBender.Bench -- [options]
//
//   --data DIR         dossier des WAV de banc, créés au besoin (défaut : $TMPDIR/dgc-bench)
//   --sizes 256,1024   tailles des WAV, en Mio
//   --passes 1,10,20,30   points de mesure, en nombre de passes ; au-delà de 20, les plus anciennes fusionnent
//   --max-gb 9         empreinte au-delà de laquelle le banc s'arrête plutôt que de faire swapper
//   --label base       nom de la série de mesures
//   --out DIR          où écrire le compte rendu (défaut : bench/mesures)

var options = new Options(args);
CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;

if (options.Get("scenario") is { } scenarioFile)
{
    var result = await Scenario.RunAsync(scenarioFile, options);
    await File.WriteAllTextAsync(options.Get("result")!, JsonSerializer.Serialize(result, Json.Options));
    return 0;
}

string data = options.Get("data") ?? Path.Combine(Path.GetTempPath(), "dgc-bench");
Directory.CreateDirectory(data);
int[] sizes = options.Ints("sizes", [256, 1024]);
int[] checkpoints = options.Ints("passes", [1, 10, 20, 30]);
double maxGb = options.Double("max-gb", 9);
string label = options.Get("label") ?? "mesure";

var report = new Report(label, Machine.Describe(), checkpoints, maxGb);
foreach (int size in sizes)
{
    string file = await Inputs.WavAsync(data, size);
    Console.Error.WriteLine($"[banc] {Path.GetFileName(file)} : {Units.Mb(new FileInfo(file).Length)}");
    var result = await Child.RunAsync<ScenarioResult>(
    [
        "--scenario", file, "--passes", string.Join(',', checkpoints), "--max-gb", maxGb.ToString(CultureInfo.InvariantCulture),
    ]);
    report.Add(result);
}

string outDir = options.Get("out") ?? Path.Combine(AppContext.BaseDirectory, "../../../../mesures");
Directory.CreateDirectory(outDir);
string stamp = DateTime.Now.ToString("yyyy-MM-dd-HHmm", CultureInfo.InvariantCulture);
string markdown = report.ToMarkdown();
await File.WriteAllTextAsync(Path.Combine(outDir, $"{stamp}-{label}.md"), markdown);
await File.WriteAllTextAsync(Path.Combine(outDir, $"{stamp}-{label}.json"), JsonSerializer.Serialize(report, Json.Options));
Console.WriteLine(markdown);
return 0;

/// <summary>Ce qu'on mesure à un nombre de passes donné.</summary>
internal sealed record Checkpoint(
    int Passes,
    MemorySample Memory,
    Timed ZoomedView,
    Timed WholeView,
    Timed Export,
    Timed Undo,
    Timed Redo,
    long MergedPasses,
    long DiskBytes);

internal sealed record ScenarioResult(
    string File,
    long Bytes,
    double Seconds,
    MemorySample Start,
    Timed Load,
    MemorySample Loaded,
    List<double> PassMs,
    List<Checkpoint> Checkpoints,
    Timed? Reset,
    string? Stopped,
    double LoadBefore,
    double LoadAfter);

/// <summary>
/// Un WAV, envoyé comme le fait le front, puis des passes par défaut, et à
/// chaque point de mesure : mémoire, vues, export, annuler, rétablir. Tout
/// passe par l'API, sur un serveur de test en mémoire : on mesure ce que
/// fait vraiment chaque requête, calcul du pourcentage modifié compris.
/// </summary>
internal static class Scenario
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    /// <summary>La vue zoomée : 1 % du signal, au milieu.</summary>
    private const string Zoomed = "start=0.5&end=0.51";

    public static async Task<ScenarioResult> RunAsync(string file, Options options)
    {
        int[] checkpoints = options.Ints("passes", [1, 10, 20, 30]);
        long maxBytes = (long)(options.Double("max-gb", 9) * (1L << 30));
        long size = new FileInfo(file).Length;
        string work = Directory.CreateTempSubdirectory("dgc-bench-bend-").FullName;

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.AddDataBender();
        builder.Services.AddSingleton<ISaveFileDialog>(new FixedDialog(Path.Combine(work, "export")));
        await using var app = builder.Build();
        app.MapDataBenderApi();
        await app.StartAsync();
        using var client = app.GetTestClient();
        client.Timeout = Timeout.InfiniteTimeSpan;

        try
        {
            double loadBefore = Machine.LoadAverage();
            var start = Measure.Settle();

            // comme le front : le corps, son nom et sa taille réelle
            FileDto loadedFile = null!;
            var load = await Measure.RunAsync(async () =>
            {
                await using var body = File.OpenRead(file);
                using var request = new HttpRequestMessage(HttpMethod.Post, "/api/files?maxMb=2000") { Content = new StreamContent(body) };
                request.Headers.Add("X-File-Name", Uri.EscapeDataString(Path.GetFileName(file)));
                request.Headers.Add("X-File-Size", size.ToString(CultureInfo.InvariantCulture));
                using var response = await client.SendAsync(request);
                response.EnsureSuccessStatusCode();
                loadedFile = (await response.Content.ReadFromJsonAsync<FileDto>(Web))!;
            });
            string api = $"/api/files/{loadedFile.Id}";
            var loaded = Measure.Settle();

            var passes = new List<double>();
            var points = new List<Checkpoint>();
            string? stopped = null;
            for (int i = 1; i <= checkpoints.Max(); i++)
            {
                if (Measure.Footprint() > maxBytes)
                {
                    stopped = $"arrêté avant la passe {i} : empreinte de {Units.Mb(Measure.Footprint())}, au-delà de la limite de {Units.Mb(maxBytes)}";
                    break;
                }

                // la passe par défaut de l'inspecteur : Xor, 15 %, blocs de 64 o, tout le signal, toute la bande
                var request = new PassRequest(
                    DestructionOperator.Xor, 0.15, 64, 0xFF, 0xFF, 1, 8, Seed: i, ProtectHeader: true, 0, 1,
                    BandLowHz: 0, BandHighHz: loadedFile.Nyquist, PreRollSeconds: 2);
                var pass = await Measure.RunAsync(async () =>
                {
                    using var response = await client.PostAsJsonAsync($"{api}/passes", request, Web);
                    response.EnsureSuccessStatusCode();
                    var result = await response.Content.ReadFromJsonAsync<PassResult>(Web);
                    if (result is not { Applied: true }) throw new InvalidOperationException("Passe sans effet.");
                });
                passes.Add(pass.Ms);
                Console.Error.WriteLine($"[banc]   passe {i} : {Units.Ms(pass.Ms)}");
                if (!checkpoints.Contains(i)) continue;

                var memory = Measure.Settle();
                var journal = app.Services.GetRequiredService<SessionStore>().Get(loadedFile.Id)!.Journal;
                long merged = journal.MergedPasses, disk = journal.DiskBytes;
                var zoomed = Measure.Median(3, () => Get(client, $"{api}/view?{Zoomed}"));
                var whole = Measure.Median(3, () => Get(client, $"{api}/view?start=0&end=1"));

                // « Enregistrer sous » : le WAV réparé, écrit tout ou rien là où le dialogue l'a dit
                var export = await Measure.RunAsync(async () =>
                {
                    using var response = await client.PostAsync($"{api}/export/save?format=repaired", null);
                    response.EnsureSuccessStatusCode();
                    var saved = await response.Content.ReadFromJsonAsync<SavedDto>(Web);
                    File.Delete(saved!.Path!);
                });

                var undo = await Measure.RunAsync(() => Post(client, $"{api}/undo"));
                var redo = await Measure.RunAsync(() => Post(client, $"{api}/redo"));
                points.Add(new Checkpoint(i, memory, zoomed, whole, export, undo, redo, merged, disk));
                Console.Error.WriteLine($"[banc]   point {i} : tas {Units.Mb(memory.LiveBytes)}, empreinte {Units.Mb(memory.FootprintBytes)}");
            }

            var reset = await Measure.RunAsync(() => Post(client, $"{api}/reset"));
            return new ScenarioResult(file, size, loadedFile.DurationSeconds, start, load, loaded, passes, points, reset, stopped, loadBefore, Machine.LoadAverage());
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }

    private static void Get(HttpClient client, string url)
    {
        using var response = client.GetAsync(url).GetAwaiter().GetResult();
        response.EnsureSuccessStatusCode();
        // le corps fait partie de la vue : il est sérialisé, envoyé et lu
        response.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
    }

    private static async Task Post(HttpClient client, string url)
    {
        using var response = await client.PostAsync(url, null);
        response.EnsureSuccessStatusCode();
    }

    /// <summary>Le dialogue « Enregistrer sous », qui répond toujours le même chemin.</summary>
    private sealed class FixedDialog(string path) : ISaveFileDialog
    {
        public Task<string?> AskAsync(string suggestedName, SaveFileType type, CancellationToken ct) => Task.FromResult<string?>(path);
    }
}

/// <summary>Les WAV du banc : 48 kHz, stéréo, 16 bits, quelques sinus et du bruit.</summary>
internal static class Inputs
{
    public static async Task<string> WavAsync(string dir, int mib)
    {
        string path = Path.Combine(dir, $"bench-{mib}.wav");
        if (File.Exists(path)) return path;

        const int rate = 48_000, channels = 2, frameSize = 4;
        long dataLength = (mib * Units.Mib - 44) / frameSize * frameSize;
        var header = new byte[44];
        Encoding.ASCII.GetBytes("RIFF").CopyTo(header, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4), (uint)(36 + dataLength));
        Encoding.ASCII.GetBytes("WAVEfmt ").CopyTo(header, 8);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(16), 16);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(20), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(22), channels);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(24), rate);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(28), rate * frameSize);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(32), frameSize);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(34), 16);
        Encoding.ASCII.GetBytes("data").CopyTo(header, 36);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(40), (uint)dataLength);

        string temp = path + ".tmp";
        await using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
        {
            await stream.WriteAsync(header);
            var chunk = new byte[1 << 20];
            uint noise = 12345;
            long frame = 0;
            for (long done = 0; done < dataLength;)
            {
                int n = (int)Math.Min(chunk.Length, dataLength - done);
                for (int i = 0; i < n; i += frameSize, frame++)
                {
                    double t = frame / (double)rate;
                    double tone = 0.2 * Math.Sin(2 * Math.PI * 220 * t) + 0.1 * Math.Sin(2 * Math.PI * 1234.5 * t)
                                + 0.05 * Math.Sin(2 * Math.PI * 7000 * t * (1 + 0.1 * Math.Sin(0.3 * t)));
                    noise = noise * 1664525 + 1013904223;
                    double white = ((noise >> 8) / (double)(1 << 24) - 0.5) * 0.1;
                    short left = (short)Math.Clamp((tone + white) * 32767, short.MinValue, short.MaxValue);
                    short right = (short)Math.Clamp((tone - white) * 32767, short.MinValue, short.MaxValue);
                    BinaryPrimitives.WriteInt16LittleEndian(chunk.AsSpan(i), left);
                    BinaryPrimitives.WriteInt16LittleEndian(chunk.AsSpan(i + 2), right);
                }
                await stream.WriteAsync(chunk.AsMemory(0, n));
                done += n;
            }
        }
        File.Move(temp, path);
        return path;
    }
}

/// <summary>Le compte rendu, en Markdown, et sa version JSON.</summary>
internal sealed class Report(string label, Dictionary<string, string> machine, int[] checkpoints, double maxGb)
{
    public string Label { get; } = label;
    public Dictionary<string, string> Host { get; } = machine;
    public int[] CheckpointPasses { get; } = checkpoints;
    public double MaxGb { get; } = maxGb;
    public string Commit { get; } = Revision(".");
    public string CoreCommit { get; } = Revision("DataGlitchCore");
    public List<ScenarioResult> Scenarios { get; } = new();

    public void Add(ScenarioResult result) => Scenarios.Add(result);

    private static string Shell(string file, string args) => DataBender.Bench.Machine.Shell(file, args).Trim();

    /// <summary>Le commit mesuré, signalé s'il porte des modifications non commitées.</summary>
    private static string Revision(string repo)
    {
        string commit = Shell("git", $"-C {repo} rev-parse --short HEAD");
        bool dirty = Shell("git", $"-C {repo} status --porcelain --untracked-files=no").Length > 0;
        return dirty ? commit + " (modifié)" : commit;
    }

    /// <summary>Les passes fusionnées à ce point (spec §7) ; la durée de la passe comprend sa fusion.</summary>
    private static string Merges(Checkpoint c, long bytes) =>
        c.MergedPasses == 0 ? "aucune" : $"{c.MergedPasses} passes fusionnées, disque {c.DiskBytes / (double)bytes:0.00} × le fichier";

    public string ToMarkdown()
    {
        var md = new StringBuilder();
        md.AppendLine($"# Banc DataBender : {Label}");
        md.AppendLine();
        md.AppendLine($"{DateTime.Now:yyyy-MM-dd HH:mm}, DataBender {Commit}, DataGlitchCore {CoreCommit}. Limite d'empreinte : {MaxGb} Go.");
        md.AppendLine();
        foreach (var (key, value) in Host) md.AppendLine($"- **{key}** : {value}");
        md.AppendLine();
        md.AppendLine("Tout passe par l'API, sur un serveur de test en mémoire. Passe par défaut de l'inspecteur : Xor, densité 15 %, " +
                      "blocs de 64 o, tout le signal, toute la bande, seed = numéro de la passe ; sa durée comprend le pourcentage " +
                      "modifié que l'API recalcule. Vue zoomée : 1 % du signal ; vue dézoomée : tout le signal ; médiane de 3. " +
                      "Export : « Enregistrer sous », WAV réparé. Tas : octets vivants après une collecte complète. " +
                      "Empreinte : `phys_footprint`.");
        foreach (var s in Scenarios)
        {
            md.AppendLine();
            md.AppendLine($"## {Path.GetFileName(s.File)} : {Units.Mb(s.Bytes)}, {s.Seconds / 60:0.0} min");
            md.AppendLine();
            md.AppendLine($"- Chargement : {Units.Ms(s.Load.Ms)}, pic {Units.Mb(s.Load.PeakFootprintDeltaBytes)} ; " +
                          $"tas {Units.Mb(s.Start.LiveBytes)} → {Units.Mb(s.Loaded.LiveBytes)}, " +
                          $"empreinte {Units.Mb(s.Start.FootprintBytes)} → {Units.Mb(s.Loaded.FootprintBytes)}");
            if (s.PassMs.Count > 0)
            {
                var sorted = s.PassMs.Order().ToList();
                md.AppendLine($"- Passes ({s.PassMs.Count}) : première {Units.Ms(s.PassMs[0])}, médiane {Units.Ms(sorted[sorted.Count / 2])}, " +
                              $"dernière {Units.Ms(s.PassMs[^1])}");
            }
            if (s.Reset is { } reset) md.AppendLine($"- Retour à l'original, en fin de série : {Units.Ms(reset.Ms)}");
            if (s.Stopped is { } stopped) md.AppendLine($"- **{stopped}**");
            md.AppendLine($"- Charge de la machine (moyenne sur une minute) : {s.LoadBefore:0.0} au début, {s.LoadAfter:0.0} à la fin, pour {Environment.ProcessorCount} cœurs");
            md.AppendLine();
            md.AppendLine("| Passes | Durée de la passe | Tas | Δ tas depuis le chargement | Empreinte | Vue zoomée | Vue dézoomée | Export | Pic de l'export | Annuler | Rétablir | Fusion |");
            md.AppendLine("|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---|");
            foreach (var c in s.Checkpoints)
            {
                md.AppendLine($"| {c.Passes} | {Units.Ms(s.PassMs[c.Passes - 1])} | {Units.Mb(c.Memory.LiveBytes)} | " +
                              $"{Units.Mb(c.Memory.LiveBytes - s.Loaded.LiveBytes)} | {Units.Mb(c.Memory.FootprintBytes)} | " +
                              $"{Units.Ms(c.ZoomedView.Ms)} | {Units.Ms(c.WholeView.Ms)} | {Units.Ms(c.Export.Ms)} | " +
                              $"{Units.Mb(c.Export.PeakFootprintDeltaBytes)} | {Units.Ms(c.Undo.Ms)} | {Units.Ms(c.Redo.Ms)} | {Merges(c, s.Bytes)} |");
            }
        }
        return md.ToString();
    }
}
