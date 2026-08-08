using DataBender.Desktop;
using Photino.NET;

// ------------------------------------------------------------------
// Fenêtre native macOS pour DataBender — sans navigateur.
//
// Photino.Blazor (le pont Blazor "Hybrid") a un bug de course au démarrage
// non résolu en amont : "There is no browser renderer with ID 3", reproduit
// ici sur .NET 8 et 9, avec plusieurs versions de Components.WebView, y
// compris sur une page vide sans aucune logique applicative (bug identique
// et toujours ouvert dans dotnet/maui#28339). Il bloque le premier rendu.
//
// On contourne entièrement ce pont cassé : Kestrel + Blazor Server tournent
// normalement dans CE process (exactement le même moteur que l'app web,
// déjà testée), et Photino.NET "brut" (sans .Blazor) ouvre juste une
// fenêtre native chargeant l'URL locale — comme un navigateur le ferait,
// mais sans barre d'adresse, sans onglets, et sans jamais lancer Safari.
// ------------------------------------------------------------------

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory,
});

// 127.0.0.1:0 : on laisse l'OS choisir un port libre, jamais de conflit
// avec une autre instance ou un autre service local.
builder.WebHost.UseUrls("http://127.0.0.1:0");
builder.Logging.SetMinimumLevel(LogLevel.Warning);

builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

var app = builder.Build();

app.UseAntiforgery();
app.MapStaticAssets();
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

await app.StartAsync();

var url = app.Urls.First();

var window = new PhotinoWindow()
    .SetTitle("DataBender")
    .SetUseOsDefaultLocation(false)
    .SetLeft(80)
    .SetTop(60)
    .SetSize(1440, 900)
    .SetMinSize(1000, 620)
    .SetResizable(true)
    .Load(url);

// Bloque jusqu'à la fermeture de la fenêtre par l'utilisateur, puis on
// arrête proprement Kestrel avant de quitter le process.
window.WaitForClose();

await app.StopAsync();
