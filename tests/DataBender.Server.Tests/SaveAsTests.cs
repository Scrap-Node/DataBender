using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace DataBender.Server.Tests;

/// <summary>
/// « Enregistrer sous », comme dans l'application native : un dialogue de
/// test répond à la place de l'utilisateur.
/// </summary>
public sealed class SaveAsTests : IAsyncLifetime
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly FakeDialog _dialog = new();
    private readonly string _dir = Directory.CreateTempSubdirectory("databender-save-").FullName;
    private WebApplication _app = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.AddDataBender();
        builder.Services.AddSingleton<ISaveFileDialog>(_dialog);
        _app = builder.Build();
        _app.MapDataBenderApi();
        await _app.StartAsync();
        _client = _app.GetTestClient();
    }

    public async Task DisposeAsync()
    {
        await _app.DisposeAsync();
        Directory.Delete(_dir, recursive: true);
    }

    [Fact]
    public async Task Host_SaysTheNativeAppHasASaveDialog()
    {
        var host = await _client.GetFromJsonAsync<HostDto>("/api/host", Json);
        Assert.True(host!.SaveDialog);
    }

    [Fact]
    public async Task SaveAs_WritesTheExportWhereTheUserChose()
    {
        string id = await UploadAsync();
        // le dialogue Windows de Photino rend le nom tel que tapé, sans extension
        _dialog.Answer = Path.Combine(_dir, "mon glitch");

        var saved = await SaveAsync(id, "repaired");

        string expected = Path.Combine(_dir, "mon glitch.wav");
        Assert.Equal(new SavedDto(true, "mon glitch.wav", expected), saved);
        Assert.Equal("essai_databent.wav", _dialog.SuggestedName);
        Assert.Equal(".wav", _dialog.Type?.Extension);
        Assert.Equal(await _client.GetByteArrayAsync($"/api/files/{id}/export"), File.ReadAllBytes(expected));
        Assert.Equal([expected], Directory.GetFiles(_dir));
    }

    [Fact]
    public async Task SaveAs_WritesTheRawExportToo()
    {
        string id = await UploadAsync();
        _dialog.Answer = Path.Combine(_dir, "brut.wav");

        await SaveAsync(id, "raw");

        Assert.Equal("essai_databent_brut.wav", _dialog.SuggestedName);
        Assert.Equal(await _client.GetByteArrayAsync($"/api/files/{id}/audio/current"), File.ReadAllBytes(_dialog.Answer));
    }

    [Fact]
    public async Task SaveAs_CancelledWritesNothing()
    {
        string id = await UploadAsync();
        _dialog.Answer = null;

        var saved = await SaveAsync(id, "repaired");

        Assert.Equal(new SavedDto(false, null, null), saved);
        Assert.Empty(Directory.GetFiles(_dir));
    }

    [Fact]
    public async Task SaveAs_SaysWhyTheFileCouldNotBeWritten()
    {
        string id = await UploadAsync();
        _dialog.Answer = Path.Combine(_dir, "dossier-absent", "son.wav");

        var response = await _client.PostAsync($"/api/files/{id}/export/save", null);

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.StartsWith("Enregistrement impossible", problem.RootElement.GetProperty("detail").GetString());
    }

    // ---------- outils ----------

    private async Task<string> UploadAsync()
    {
        var content = new ByteArrayContent(ApiTests.Wav(seconds: 1));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/files") { Content = content };
        request.Headers.Add("X-File-Name", "essai.wav");
        var response = await _client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        using var file = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return file.RootElement.GetProperty("id").GetString()!;
    }

    private async Task<SavedDto> SaveAsync(string id, string format)
    {
        var response = await _client.PostAsync($"/api/files/{id}/export/save?format={format}", null);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<SavedDto>(Json))!;
    }

    private sealed class FakeDialog : ISaveFileDialog
    {
        public string? Answer { get; set; }
        public string? SuggestedName { get; private set; }
        public SaveFileType? Type { get; private set; }

        public Task<string?> AskAsync(string suggestedName, SaveFileType type, CancellationToken ct)
        {
            SuggestedName = suggestedName;
            Type = type;
            return Task.FromResult(Answer);
        }
    }
}
