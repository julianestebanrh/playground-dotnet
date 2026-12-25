using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Playground.App.Core;
using Playground.App.Services;

namespace Playground.App.Api;

/// <summary>The application itself: the page, its state, the templates, the preferences and the file manager.</summary>
public static partial class Endpoints
{
    static void MapApp(WebApplication app, RouteGroupBuilder api, SdkService sdks, ProjectService projects, PreferencesService prefs)
    {
        // The page itself is served here, not as a static file: it carries the saved preferences.
        async Task<IResult> Page(HttpResponse response, CancellationToken ct)
        {
            await using var file = app.Environment.WebRootFileProvider.GetFileInfo("index.html").CreateReadStream();
            var page = await new StreamReader(file).ReadToEndAsync(ct);
            response.Headers.CacheControl = "no-store";
            return Results.Content(prefs.InjectInto(page), "text/html; charset=utf-8");
        }
        app.MapGet("/", Page);
        app.MapGet("/index.html", Page);

        api.MapGet("/state", (DesktopShell shell) => new
        {
            version = AppVersion.Current,
            os = RuntimeInformation.OSDescription,
            platform = OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "mac" : "linux",
            arch = RuntimeInformation.OSArchitecture.ToString(),
            cores = Environment.ProcessorCount,
            home = Paths.Home,
            defaultSdk = sdks.Default()?.Version,
            sdks = sdks.Installed(),
            desktop = shell.Window is not null, // native file dialogs are available
        });

        api.MapGet("/templates", () => Templates.All.Select(t => new { t.Id, t.Name, t.Description, t.Icon, t.Tags, t.Db, packages = t.Packages.Select(p => p.Id) }));

        api.MapPut("/prefs", (Dictionary<string, JsonElement> patch) => { prefs.Update(patch); return Results.NoContent(); });

        api.MapPost("/reveal", (RevealRequest r) =>
        {
            var path = r.Project is null ? Paths.Home : projects.Dir(r.Project);
            Reveal(path);
            return Results.NoContent();
        });
    }

    static void Reveal(string path)
    {
        var psi = OperatingSystem.IsMacOS() ? new ProcessStartInfo("open") { ArgumentList = { path } }
            : OperatingSystem.IsWindows() ? new ProcessStartInfo("explorer.exe") { ArgumentList = { path } }
            : new ProcessStartInfo("xdg-open") { ArgumentList = { path } };
        psi.UseShellExecute = false;
        Process.Start(psi);
    }
}

public sealed record RevealRequest(string? Project);
