using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace DataBender.Server;

/// <summary>
/// Ce que les deux hôtes partagent, l'application web (DataBender.WebHost)
/// comme la fenêtre native (DataBender.Desktop) : l'API sous <c>/api</c> et le
/// front Angular à la racine.
/// </summary>
public static class DataBenderServer
{
    /// <summary>Services de l'API, et accès aux fichiers du front.</summary>
    public static WebApplicationBuilder AddDataBender(this WebApplicationBuilder builder)
    {
        // Le front vit dans le wwwroot de cette bibliothèque. Depuis bin/, en
        // développement comme dans la fenêtre native, ses fichiers ne sont
        // visibles qu'à travers le manifeste des ressources statiques, que
        // l'hôte ne charge de lui-même qu'en environnement Development. Une
        // fois publiés, ils sont copiés dans le wwwroot de l'hôte et l'appel ne
        // fait plus rien.
        builder.WebHost.UseStaticWebAssets();

        // Erreurs imprévues en ProblemDetails : le front lit leur « detail » comme celui des refus
        builder.Services.AddProblemDetails();
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<SessionStore>();
        builder.Services.AddHostedService<SessionSweeper>();
        builder.Services.ConfigureHttpJsonOptions(o =>
            o.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
        return builder;
    }

    /// <summary>
    /// Arrête l'hôte, puis le libère. Arrêter ne suffit pas : c'est en
    /// libérant l'hôte que ses services le sont, dont le store des sessions,
    /// qui supprime alors son dossier de travail (copies des WAV, segments).
    /// <c>app.Run()</c> le fait de lui-même ; la fenêtre native, qui démarre
    /// et arrête l'hôte à la main, passe par ici.
    /// </summary>
    public static void StopAndDispose(this WebApplication app)
    {
        app.StopAsync().GetAwaiter().GetResult();
        app.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    /// <summary>Front à la racine, API sous <c>/api</c>.</summary>
    public static WebApplication MapDataBender(this WebApplication app)
    {
        app.MapStaticAssets();
        app.MapDataBenderApi();

        // Une adresse d'API inconnue répond 404, plutôt que la page du front
        app.MapFallback("/api/{**rest}", () => Results.NotFound());
        // L'application tient en une page : toute autre adresse y retombe
        app.MapFallbackToFile("index.html");
        return app;
    }
}
