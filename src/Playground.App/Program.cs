using System.Diagnostics;
using System.Drawing;
using Microsoft.AspNetCore.WebUtilities;
using Photino.NET;
using Playground.App.Api;
using Playground.App.Core;
using Playground.App.Services;

namespace Playground.App;

// Playground .NET: an ASP.NET Core minimal API on a random loopback port, hosted inside a native Photino window.
// Pass --browser to skip the window and open the UI in your default browser instead (handy for development).

// Main stays synchronous and [STAThread]: WebView2 needs a single-threaded apartment on Windows, and an
// async entry point cannot provide one (the window opens but stays black).
internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        WinConsole.AttachToParent();

        var browserMode = args.Contains("--browser");
        var noOpen = args.Contains("--no-open");
        var portArg = args.SkipWhile(a => a != "--port").Skip(1).FirstOrDefault();
        var port = int.TryParse(portArg, out var p) ? p : 0;

        var app = Build(args, port);

        app.Start(); // synchronous on purpose: the window must be created on this (STA) thread, not a pool thread
        var baseUrl = app.Urls.First().Replace("[::1]", "127.0.0.1");
        var launchUrl = $"{baseUrl}/?t={Security.Token}";

        if (browserMode)
        {
            Console.WriteLine($"Playground .NET is running.\n  {launchUrl}\nPress Ctrl+C to stop.");
            if (!noOpen) OpenInBrowser(launchUrl);
            app.WaitForShutdown();
            return;
        }

        try
        {
            // Photino's default user agent is "Photino WebView". Monaco picks its keybindings from it, so without
            // an OS token it assumes Linux/Windows (Ctrl+Z / Ctrl+A) even on macOS (where users press Cmd+Z / Cmd+A).
            var userAgent = OperatingSystem.IsMacOS()
                ? "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/605.1.15 (KHTML, like Gecko) PlaygroundDotNet"
                : OperatingSystem.IsWindows()
                    ? "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) PlaygroundDotNet"
                    : "Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 (KHTML, like Gecko) PlaygroundDotNet";

            var window = new PhotinoWindow()
                .SetTitle("Playground .NET")
                .SetUserAgent(userAgent)
                .SetUseOsDefaultSize(false)
                .SetSize(new Size(1480, 920))
                .SetMinSize(1000, 640)
                .Center()
                .SetResizable(true)
                .SetDevToolsEnabled(true)
                .SetContextMenuEnabled(true);

            // macOS takes the icon from the .app bundle; the other platforms need it set on the window.
            var icon = Path.Combine(AppContext.BaseDirectory, "Assets", OperatingSystem.IsWindows() ? "icon.ico" : "icon.png");
            if (!OperatingSystem.IsMacOS() && File.Exists(icon)) window.SetIconFile(icon);
            app.Services.GetRequiredService<DesktopShell>().Window = window;
            window.Load(launchUrl);

            // Closing the window, by hand or on SIGTERM, ends the process on macOS without returning from WaitForClose,
            // so the running programs are stopped here.
            window.RegisterWindowClosingHandler((_, _) =>
            {
                app.Services.GetRequiredService<Runner>().StopAll();
                return false; // let it close
            });

            // Blocks the main thread until the window is closed.
            DesktopShell.RunWindow(app.Lifetime, ready =>
            {
                window.RegisterWindowCreatedHandler((_, _) => ready());
                window.WaitForClose();
            }, () => window.Invoke(window.Close));
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Could not open the native window ({ex.Message}). Falling back to your browser.");
            Console.WriteLine($"  {launchUrl}\nPress Ctrl+C to stop.");
            OpenInBrowser(launchUrl);
            app.WaitForShutdown();
            return;
        }

        app.StopAsync().GetAwaiter().GetResult();
    }

    /// <summary>The server as it runs, not yet started: services, local-only guard, error handling and routes.</summary>
    internal static WebApplication Build(string[] args, int port)
    {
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

        // A request the framework cannot read is thrown to the handler below; by default it answers without a body.
        builder.Services.Configure<RouteHandlerOptions>(o => o.ThrowOnBadRequest = true);

        builder.Services.AddSingleton<SdkService>();
        builder.Services.AddSingleton<NuGetService>();
        builder.Services.AddSingleton<ProjectService>();
        builder.Services.AddSingleton<DbService>();
        builder.Services.AddSingleton<DockerService>();
        builder.Services.AddSingleton<CodeService>();
        builder.Services.AddSingleton<Runner>();
        builder.Services.AddSingleton<DesktopShell>();
        builder.Services.AddSingleton<PreferencesService>();

        var app = builder.Build();

        app.UseLocalOnly();
        // Routing and the body reader refuse some requests with a status alone: 404, 405, 413, 415.
        app.UseStatusCodePages(status => status.HttpContext.Request.Path.StartsWithSegments("/api")
            ? status.HttpContext.Response.WriteAsJsonAsync(new { error = ReasonPhrases.GetReasonPhrase(status.HttpContext.Response.StatusCode) })
            : Task.CompletedTask);
        app.Use(async (ctx, next) =>
        {
            try { await next(); }
            catch (ApiException ex) when (!ctx.Response.HasStarted)
            {
                ctx.Response.StatusCode = ex.Status;
                await ctx.Response.WriteAsJsonAsync(new { error = ex.Message });
            }
            catch (BadHttpRequestException ex) when (!ctx.Response.HasStarted && ctx.Request.Path.StartsWithSegments("/api"))
            {
                ctx.Response.StatusCode = ex.StatusCode;
                await ctx.Response.WriteAsJsonAsync(new { error = ex.Message });
            }
            catch (Exception ex) when (!ctx.Response.HasStarted && ctx.Request.Path.StartsWithSegments("/api"))
            {
                ctx.Response.StatusCode = 500;
                await ctx.Response.WriteAsJsonAsync(new { error = ex.Message });
            }
        });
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

        return app;
    }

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
}
