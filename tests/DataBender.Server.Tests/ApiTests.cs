using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace DataBender.Server.Tests;

/// <summary>
/// L'API telle que le front l'appelle, sur un serveur de test en mémoire et un
/// WAV construit ici : pas de front, pas de fichier sur disque.
/// </summary>
public sealed class ApiTests : IAsyncLifetime
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    private WebApplication _app = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.AddDataBender();
        _app = builder.Build();
        _app.MapDataBenderApi();
        await _app.StartAsync();
        _client = _app.GetTestClient();
    }

    public async Task DisposeAsync() => await _app.DisposeAsync();

    // ---------- fichiers ----------

    [Fact]
    public async Task Limits_GiveDefaultCapAndACeilingOnASliderStep()
    {
        var limits = await _client.GetFromJsonAsync<LimitsDto>("/api/limits", Json);
        Assert.Equal(200, limits!.DefaultMaxMb);
        Assert.Equal(0, limits.MaxMbCeiling % 50);
    }

    [Fact]
    public async Task Upload_DescribesTheWav()
    {
        var wav = Wav(seconds: 1);
        var file = await UploadAsync(wav);

        Assert.Equal("essai.wav", file.FileName);
        Assert.Equal(wav.Length, file.Length);
        Assert.False(file.Truncated);
        Assert.Equal(new FormatDto(8000, 1, 16), file.Format);
        Assert.Equal(1.0, file.DurationSeconds, 3);
        Assert.Equal(44, file.PayloadStart);
        Assert.Equal(4000, file.Nyquist);
        Assert.Equal(DataBenderApi.OverviewBuckets, file.Overview.Min.Length);
        Assert.Equal(0, file.History.Passes);
    }

    [Fact]
    public async Task Upload_KeepsTheCapAndSaysTheFileWasCut()
    {
        // 1,25 Mo de signal pour un cap d'1 Mo : le navigateur n'envoie que le
        // premier Mo, et la taille réelle dans X-File-Size.
        var wav = Wav(seconds: 82);
        var sent = wav.AsSpan(0, 1024 * 1024).ToArray();
        var file = await UploadAsync(sent, maxMb: 1, declaredSize: wav.Length);

        Assert.True(file.Truncated);
        Assert.Equal(1024 * 1024, file.Length);
    }

    [Fact]
    public async Task Upload_RefusesWhatIsNotAWav()
    {
        var response = await PostFileAsync(Encoding.ASCII.GetBytes("pas un wav du tout"), "note.txt");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("WAV PCM", await DetailAsync(response));
    }

    [Fact]
    public async Task UnknownFile_IsA404ThatSaysToReload()
    {
        var response = await _client.GetAsync("/api/files/inconnu/view");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Contains("recharge", await DetailAsync(response));
    }

    [Fact]
    public async Task Delete_ForgetsTheFile()
    {
        var file = await UploadAsync(Wav(seconds: 1));
        Assert.Equal(HttpStatusCode.NoContent, (await _client.DeleteAsync($"/api/files/{file.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync($"/api/files/{file.Id}/view")).StatusCode);
    }

    // ---------- rendu ----------

    [Fact]
    public async Task View_DrawsEveryLayerOfTheRequestedWindow()
    {
        var file = await UploadAsync(Wav(seconds: 2));
        var view = await _client.GetFromJsonAsync<ViewDto>($"/api/files/{file.Id}/view?start=0.25&end=0.75", Json);

        Assert.Equal(0.25, view!.Start, 6);
        Assert.Equal(0.75, view.End, 6);
        Assert.Equal(DataBenderApi.Buckets, view.Original.Min.Length);
        Assert.Equal(DataBenderApi.Buckets, view.Current.Max.Length);
        Assert.Equal(DataBenderApi.Buckets, view.Diff.Length);
        Assert.Equal(view.Spectro.Columns * view.Spectro.Rows, view.Spectro.Cells.Length);
        // rien n'a encore été détruit
        Assert.All(view.Diff, d => Assert.Equal(0f, d));
    }

    // ---------- destruction ----------

    [Fact]
    public async Task Pass_DestroysThenUndoRedoAndResetFollowTheJournal()
    {
        var file = await UploadAsync(Wav(seconds: 1));

        var pass = await PassAsync(file.Id, density: 1.0);
        Assert.True(pass.Applied);
        Assert.True(pass.EditCount > 0);
        Assert.True(pass.History.CanUndo);
        Assert.Equal(1, pass.History.Passes);
        Assert.Equal(1, pass.History.Version);
        Assert.True(pass.History.ChangedPct > 0);
        Assert.Equal(pass.BytesChanged, pass.History.TotalChanged);
        Assert.NotNull(pass.Loop);

        var undo = await StepAsync(file.Id, "undo");
        Assert.True(undo.Changed);
        Assert.Equal(0, undo.History.TotalChanged);
        Assert.True(undo.History.CanRedo);
        Assert.Equal(0, undo.History.ChangedPct);

        var redo = await StepAsync(file.Id, "redo");
        Assert.True(redo.Changed);
        Assert.Equal(pass.BytesChanged, redo.History.TotalChanged);

        var reset = await StepAsync(file.Id, "reset");
        Assert.True(reset.Changed);
        Assert.Equal(0, reset.History.Passes);
        Assert.False(reset.History.CanRedo);
        Assert.Equal(0, reset.History.TotalChanged);

        // déjà à l'original : rien ne change
        Assert.False((await StepAsync(file.Id, "reset")).Changed);
    }

    [Fact]
    public async Task History_KeepsTwentyPasses_AndResetStillErasesTheMergedOnes()
    {
        var file = await UploadAsync(Wav(seconds: 1));
        for (int i = 0; i < 21; i++) Assert.True((await PassAsync(file.Id, density: 1.0)).Applied);

        // D7 : 20 passes annulables ; la plus ancienne a fusionné et reste en place (spec §7)
        StepResult step;
        int undone = 0;
        while ((step = await StepAsync(file.Id, "undo")).Changed) undone++;
        Assert.Equal(20, undone);
        Assert.Equal(0, step.History.Passes);
        Assert.False(step.History.CanUndo);
        Assert.True(step.History.ChangedPct > 0);
        Assert.True(step.History.TotalChanged > 0);
        // le front s'en sert pour garder « Revenir à l'original » actif et compter les passes en vigueur
        Assert.Equal(1, step.History.MergedPasses);

        // le retour à l'original change bien les octets : l'audio en cache est périmé
        var reset = await StepAsync(file.Id, "reset");
        Assert.True(reset.Changed);
        Assert.True(reset.History.Version > step.History.Version);
        Assert.Equal(0, reset.History.ChangedPct);
        Assert.Equal(0, reset.History.MergedPasses);
        Assert.False((await StepAsync(file.Id, "reset")).Changed);
    }

    [Fact]
    public async Task Pass_SaysWhenNothingWasTouched()
    {
        var file = await UploadAsync(Wav(seconds: 1));
        var pass = await PassAsync(file.Id, density: 0);
        Assert.False(pass.Applied);
        Assert.Equal(0, pass.History.Passes);
    }

    [Fact]
    public async Task Pass_LeavesTheHeaderAloneWhenProtected()
    {
        var wav = Wav(seconds: 1);
        var file = await UploadAsync(wav);
        await PassAsync(file.Id, density: 1.0);

        var current = await _client.GetByteArrayAsync($"/api/files/{file.Id}/audio/current");
        Assert.Equal(wav.AsSpan(0, 44).ToArray(), current.AsSpan(0, 44).ToArray());
        Assert.NotEqual(wav, current);
    }

    // ---------- écoute et export ----------

    [Fact]
    public async Task Audio_GivesTheOriginalUntouched_AndExportNamesTheResult()
    {
        var wav = Wav(seconds: 1);
        var file = await UploadAsync(wav);
        await PassAsync(file.Id, density: 1.0);

        Assert.Equal(wav, await _client.GetByteArrayAsync($"/api/files/{file.Id}/audio/original"));

        var export = await _client.GetAsync($"/api/files/{file.Id}/export");
        Assert.Equal("audio/wav", export.Content.Headers.ContentType?.MediaType);
        Assert.Equal("essai_databent.wav", export.Content.Headers.ContentDisposition?.FileName?.Trim('"'));
        Assert.Equal(await _client.GetByteArrayAsync($"/api/files/{file.Id}/audio/current"), await export.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task Audio_AnswersRangeRequests()
    {
        var wav = Wav(seconds: 1);
        var file = await UploadAsync(wav);

        using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/files/{file.Id}/audio/original");
        request.Headers.Range = new RangeHeaderValue(10, 109);
        using var response = await _client.SendAsync(request);

        Assert.Equal(HttpStatusCode.PartialContent, response.StatusCode);
        Assert.Equal($"bytes 10-109/{wav.Length}", response.Content.Headers.ContentRange?.ToString());
        Assert.Equal(wav.AsSpan(10, 100).ToArray(), await response.Content.ReadAsByteArrayAsync());
        Assert.Contains("bytes", response.Headers.AcceptRanges);
    }

    [Fact]
    public async Task Audio_RefusesAStaleVersionOfTheDestroyedTrack()
    {
        var wav = Wav(seconds: 1);
        var file = await UploadAsync(wav);
        int before = file.History.Version;
        var pass = await PassAsync(file.Id, density: 1.0);
        Assert.NotEqual(before, pass.History.Version);

        var stale = await _client.GetAsync($"/api/files/{file.Id}/audio/current?v={before}");
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);

        var fresh = await _client.GetAsync($"/api/files/{file.Id}/audio/current?v={pass.History.Version}");
        Assert.Equal(HttpStatusCode.OK, fresh.StatusCode);
        Assert.NotEqual(wav, await fresh.Content.ReadAsByteArrayAsync());

        // l'original ne change jamais : il n'a pas de version
        Assert.Equal(wav, await _client.GetByteArrayAsync($"/api/files/{file.Id}/audio/original?v={before}"));
    }

    [Fact]
    public async Task Export_RawIsTheCurrentBuffer_RepairedRestoresTheHeader()
    {
        var wav = Wav(seconds: 1);
        var file = await UploadAsync(wav);
        await PassAsync(file.Id, density: 1.0, protectHeader: false);
        var current = await _client.GetByteArrayAsync($"/api/files/{file.Id}/audio/current");
        Assert.NotEqual(wav.AsSpan(0, 44).ToArray(), current.AsSpan(0, 44).ToArray());

        var raw = await _client.GetAsync($"/api/files/{file.Id}/export?format=raw");
        Assert.Equal("essai_databent_brut.wav", raw.Content.Headers.ContentDisposition?.FileName?.Trim('"'));
        Assert.Equal(current, await raw.Content.ReadAsByteArrayAsync());

        var repaired = await _client.GetByteArrayAsync($"/api/files/{file.Id}/export?format=repaired");
        Assert.Equal(wav.AsSpan(0, 44).ToArray(), repaired.AsSpan(0, 44).ToArray());
        Assert.Equal(current.AsSpan(44).ToArray(), repaired.AsSpan(44).ToArray());
    }

    [Fact]
    public async Task Export_AnnouncesItsLength()
    {
        var wav = Wav(seconds: 1);
        var file = await UploadAsync(wav);

        var export = await _client.GetAsync($"/api/files/{file.Id}/export");

        Assert.Equal(wav.Length, export.Content.Headers.ContentLength);
    }

    [Fact]
    public async Task Export_RefusesAnUnknownFormat()
    {
        var file = await UploadAsync(Wav(seconds: 1));
        var response = await _client.GetAsync($"/api/files/{file.Id}/export?format=mp3");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("repaired, raw", await DetailAsync(response));
    }

    [Fact]
    public async Task Host_HasNoSaveDialogOnTheWeb()
    {
        var host = await _client.GetFromJsonAsync<HostDto>("/api/host", Json);
        Assert.False(host!.SaveDialog);
    }

    [Fact]
    public async Task SaveAs_IsUnavailableOnTheWeb()
    {
        var file = await UploadAsync(Wav(seconds: 1));
        var response = await _client.PostAsync($"/api/files/{file.Id}/export/save", null);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Contains("application", await DetailAsync(response));
    }

    [Theory]
    [InlineData("start=NaN&end=1")]
    [InlineData("start=0&end=NaN")]
    [InlineData("start=-Infinity&end=0.5")]
    [InlineData("start=0&end=Infinity")]
    public async Task View_RefusesBoundsThatAreNotFinite(string query)
    {
        var file = await UploadAsync(Wav(seconds: 1));
        var response = await _client.GetAsync($"/api/files/{file.Id}/view?{query}");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("finis", await DetailAsync(response));
    }

    [Fact]
    public async Task Delete_DuringAPass_AnswersAtOnce_AndLeavesThePassItsFolder()
    {
        var file = await UploadAsync(Wav(seconds: 1));
        var store = _app.Services.GetRequiredService<SessionStore>();
        var session = store.Get(file.Id)!;
        Assert.True(await session.EnterAsync()); // une passe longue tient le verrou

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var deleted = await _client.DeleteAsync($"/api/files/{file.Id}");
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), $"DELETE a attendu {watch.Elapsed}");
        Assert.True(File.Exists(Path.Combine(session.Directory!, "source.wav"))); // la passe lit toujours sa copie

        var view = await _client.GetAsync($"/api/files/{file.Id}/view");
        Assert.Equal(HttpStatusCode.NotFound, view.StatusCode);

        session.Exit();
        for (int i = 0; i < 200 && Directory.Exists(session.Directory); i++) await Task.Delay(10);
        Assert.False(Directory.Exists(session.Directory));
    }

    [Fact]
    public async Task Upload_RefusesAWavWithoutSampleRate()
    {
        var wav = Wav(seconds: 1);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(24), 0);
        var response = await PostFileAsync(wav, "sans-frequence.wav");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("WAV PCM", await DetailAsync(response));
    }

    [Fact]
    public async Task Delete_RightAfterAReset_LeavesNothingOnDisk()
    {
        // le retour à l'original supprime ses fichiers en tâche de fond (DataGlitchCore 0.7.1) :
        // fermer la session juste après doit les attendre avant de supprimer le dossier
        var file = await UploadAsync(Wav(seconds: 2));
        for (int i = 0; i < 3; i++) await PassAsync(file.Id, density: 0.5);
        string directory = _app.Services.GetRequiredService<SessionStore>().Get(file.Id)!.Directory!;
        Assert.True((await StepAsync(file.Id, "reset")).Changed);

        Assert.Equal(HttpStatusCode.NoContent, (await _client.DeleteAsync($"/api/files/{file.Id}")).StatusCode);
        Assert.False(Directory.Exists(directory));
    }

    [Fact]
    public async Task ConcurrentRequests_AreSerialized_WithoutAWriteConflict()
    {
        // le cœur refuse deux écritures concurrentes (InvalidOperationException) : toutes passent par le verrou de la session
        var file = await UploadAsync(Wav(seconds: 2));
        var requests = new List<Task<HttpResponseMessage>>();
        for (int i = 0; i < 6; i++)
        {
            var pass = new PassRequest(
                DataGlitchCore.Core.DestructionOperator.Xor, 0.3, BlockSize: 64, XorMask: 0xFF, FixedValue: 0xFF,
                BitRotate: 1, MaxShiftBlocks: 8, Seed: i, ProtectHeader: true, RegionStart: 0, RegionEnd: 1,
                BandLowHz: 20, BandHighHz: i % 2 == 0 ? 4000 : 2000, PreRollSeconds: 0.5);
            requests.Add(_client.PostAsJsonAsync($"/api/files/{file.Id}/passes", pass, Json));
            requests.Add(_client.PostAsync($"/api/files/{file.Id}/{(i % 3 == 2 ? "reset" : i % 2 == 0 ? "undo" : "redo")}", null));
            requests.Add(_client.GetAsync($"/api/files/{file.Id}/view?start=0&end=1"));
            requests.Add(_client.GetAsync($"/api/files/{file.Id}/export"));
        }

        foreach (var response in await Task.WhenAll(requests))
            Assert.True(response.IsSuccessStatusCode, $"{response.RequestMessage!.RequestUri} : {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
    }

    [Fact]
    public async Task Audio_RefusesAnUnknownTrack()
    {
        var file = await UploadAsync(Wav(seconds: 1));
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync($"/api/files/{file.Id}/audio/autre")).StatusCode);
    }

    // ---------- outils ----------

    /// <summary>WAV PCM 16 bits mono à 8 kHz : une sinusoïde à 440 Hz.</summary>
    internal static byte[] Wav(double seconds)
    {
        int samples = (int)(8000 * seconds);
        int dataLength = samples * 2;
        var bytes = new byte[44 + dataLength];
        var span = bytes.AsSpan();
        Encoding.ASCII.GetBytes("RIFF").CopyTo(span);
        BinaryPrimitives.WriteInt32LittleEndian(span[4..], 36 + dataLength);
        Encoding.ASCII.GetBytes("WAVEfmt ").CopyTo(span[8..]);
        BinaryPrimitives.WriteInt32LittleEndian(span[16..], 16);
        BinaryPrimitives.WriteInt16LittleEndian(span[20..], 1);
        BinaryPrimitives.WriteInt16LittleEndian(span[22..], 1);
        BinaryPrimitives.WriteInt32LittleEndian(span[24..], 8000);
        BinaryPrimitives.WriteInt32LittleEndian(span[28..], 16000);
        BinaryPrimitives.WriteInt16LittleEndian(span[32..], 2);
        BinaryPrimitives.WriteInt16LittleEndian(span[34..], 16);
        Encoding.ASCII.GetBytes("data").CopyTo(span[36..]);
        BinaryPrimitives.WriteInt32LittleEndian(span[40..], dataLength);
        for (int i = 0; i < samples; i++)
        {
            short v = (short)(Math.Sin(2 * Math.PI * 440 * i / 8000) * 12000);
            BinaryPrimitives.WriteInt16LittleEndian(span[(44 + i * 2)..], v);
        }
        return bytes;
    }

    private async Task<FileDto> UploadAsync(byte[] body, int maxMb = 200, long? declaredSize = null)
    {
        var response = await PostFileAsync(body, "essai.wav", maxMb, declaredSize);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<FileDto>(Json))!;
    }

    private Task<HttpResponseMessage> PostFileAsync(byte[] body, string name, int maxMb = 200, long? declaredSize = null)
    {
        var content = new ByteArrayContent(body);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        var request = new HttpRequestMessage(HttpMethod.Post, $"/api/files?maxMb={maxMb}") { Content = content };
        request.Headers.Add("X-File-Name", Uri.EscapeDataString(name));
        request.Headers.Add("X-File-Size", (declaredSize ?? body.Length).ToString());
        return _client.SendAsync(request);
    }

    private async Task<PassResult> PassAsync(string id, double density, bool protectHeader = true)
    {
        var request = new PassRequest(
            DataGlitchCore.Core.DestructionOperator.Xor, density, BlockSize: 64, XorMask: 0xFF, FixedValue: 0xFF,
            BitRotate: 1, MaxShiftBlocks: 8, Seed: 42, ProtectHeader: protectHeader, RegionStart: 0, RegionEnd: 1,
            BandLowHz: 20, BandHighHz: 4000, PreRollSeconds: 0.5);
        var response = await _client.PostAsJsonAsync($"/api/files/{id}/passes", request, Json);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<PassResult>(Json))!;
    }

    private async Task<StepResult> StepAsync(string id, string step)
    {
        var response = await _client.PostAsync($"/api/files/{id}/{step}", null);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<StepResult>(Json))!;
    }

    private static async Task<string> DetailAsync(HttpResponseMessage response)
    {
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return problem.RootElement.GetProperty("detail").GetString() ?? "";
    }
}
