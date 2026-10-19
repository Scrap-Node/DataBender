using DataBender.Server;

// DataBender dans le navigateur : l'API sous /api et le front Angular à la
// racine, tels que DataBender.Server les décrit. La fenêtre native
// (DataBender.Desktop) sert exactement la même chose.
var builder = WebApplication.CreateBuilder(args);
builder.AddDataBender();

var app = builder.Build();
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler();
    app.UseHsts();
}
app.MapDataBender();
app.Run();
