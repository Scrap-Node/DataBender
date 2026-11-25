using System.Net.Http.Headers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace DataBender.Server.Tests;

/// <summary>L'arrêt de l'hôte, tel que le fait la fenêtre native (DataBender.Desktop).</summary>
public sealed class HostLifetimeTests
{
    [Fact]
    public async Task StopAndDispose_DeletesTheWorkFolder_StopAloneDoesNot()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.AddDataBender();
        var app = builder.Build();
        app.MapDataBenderApi();
        await app.StartAsync();

        var content = new ByteArrayContent(ApiTests.Wav(seconds: 1));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        (await app.GetTestClient().PostAsync("/api/files", content)).EnsureSuccessStatusCode();
        string root = app.Services.GetRequiredService<SessionStore>().Root;
        Assert.True(Directory.Exists(root));

        // ce que faisait la fenêtre native : arrêter, sans libérer
        await app.StopAsync();
        Assert.True(Directory.Exists(root), "arrêter seul ne libère pas le store");

        app.StopAndDispose();
        Assert.False(Directory.Exists(root));
    }
}
