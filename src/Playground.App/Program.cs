using System.Diagnostics;
using System.Drawing;
using System.Text.Json;
using Photino.NET;
using Playground.App.Api;
using Playground.App.Core;
using Playground.App.Services;

// Playground .NET: an ASP.NET Core minimal API on a random loopback port, hosted inside a native Photino window.
// Pass --browser to skip the window and open the UI in your default browser instead (handy for development).

var browserMode = args.Contains("--browser");
var noOpen = args.Contains("--no-open");
var portArg = args.SkipWhile(a => a != "--port").Skip(1).FirstOrDefault();
var port = int.TryParse(portArg, out var p) ? p : 0;

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args.Where(a => a is not ("--browser" or "--no-open")).ToArray(),
    ContentRootPath = AppContext.BaseDirectory,
    WebRootPath = Environment.GetEnvironmentVariable("PG_WWWROOT") ?? Path.Combine(AppContext.BaseDirectory, "wwwroot"), // PG_WWWROOT: serve the UI straight from source while developing
});
builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
builder.Logging.ClearProviders();
builder.Services.ConfigureHttpJsonOptions(o =>
{
    o.SerializerOptions.PropertyNamingPolicy = Net.Json.PropertyNamingPolicy;
    o.SerializerOptions.DefaultIgnoreCondition = Net.Json.DefaultIgnoreCondition;
    foreach (var c in Net.Json.Converters) o.SerializerOptions.Converters.Add(c);
});

builder.Services.AddSingleton<SdkService>();
builder.Services.AddSingleton<NuGetService>();
builder.Services.AddSingleton<ProjectService>();
builder.Services.AddSingleton<DbService>();
builder.Services.AddSingleton<DockerService>();
builder.Services.AddSingleton<Runner>();

var app = builder.Build();

app.UseLocalOnly();
app.Use(async (ctx, next) =>
{
    try { await next(); }
    catch (ApiException ex) when (!ctx.Response.HasStarted)
    {
        ctx.Response.StatusCode = ex.Status;
        await ctx.Response.WriteAsJsonAsync(new { error = ex.Message });
    }
    catch (Exception ex) when (!ctx.Response.HasStarted && ctx.Request.Path.StartsWithSegments("/api"))
    {
        ctx.Response.StatusCode = 500;
        await ctx.Response.WriteAsJsonAsync(new { error = ex.Message });
    }
});
app.UseDefaultFiles();
app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = ctx =>
    {
        // The UI has no build step, so always revalidate; the heavy Monaco bundle is immutable per app version.
        ctx.Context.Response.Headers.CacheControl = ctx.File.PhysicalPath?.Contains($"{Path.DirectorySeparatorChar}lib{Path.DirectorySeparatorChar}") == true
            ? "private, max-age=3600" : "no-cache";
    },
});
Endpoints.Map(app);

app.Lifetime.ApplicationStopping.Register(() => app.Services.GetRequiredService<Runner>().StopAll());

await app.StartAsync();
var baseUrl = app.Urls.First().Replace("[::1]", "127.0.0.1");
var launchUrl = $"{baseUrl}/?t={Security.Token}";

if (browserMode)
{
    Console.WriteLine($"Playground .NET is running.\n  {launchUrl}\nPress Ctrl+C to stop.");
    if (!noOpen) OpenInBrowser(launchUrl);
    await app.WaitForShutdownAsync();
    return;
}

try
{
    var window = new PhotinoWindow()
        .SetTitle("Playground .NET")
        .SetUseOsDefaultSize(false)
        .SetSize(new Size(1480, 920))
        .SetMinSize(1000, 640)
        .Center()
        .SetResizable(true)
        .SetDevToolsEnabled(true)
        .SetContextMenuEnabled(true)
        .Load(launchUrl);

    window.WaitForClose(); // blocks the main thread until the window is closed
}
catch (Exception ex)
{
    Console.Error.WriteLine($"Could not open the native window ({ex.Message}). Falling back to your browser.");
    Console.WriteLine($"  {launchUrl}\nPress Ctrl+C to stop.");
    OpenInBrowser(launchUrl);
    await app.WaitForShutdownAsync();
    return;
}

await app.StopAsync();

static void OpenInBrowser(string url)
{
    try
    {
        var psi = OperatingSystem.IsMacOS() ? new ProcessStartInfo("open") { ArgumentList = { url } }
            : OperatingSystem.IsWindows() ? new ProcessStartInfo("cmd") { ArgumentList = { "/c", "start", "", url } }
            : new ProcessStartInfo("xdg-open") { ArgumentList = { url } };
        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        Process.Start(psi);
    }
    catch { /* the URL is printed anyway */ }
}
