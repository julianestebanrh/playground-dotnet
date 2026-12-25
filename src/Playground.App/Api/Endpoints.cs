using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Channels;
using Playground.App.Core;
using Playground.App.Services;

namespace Playground.App.Api;

public static class Endpoints
{
    static readonly string[] AlignedPrefixes = ["Microsoft.EntityFrameworkCore", "Microsoft.Extensions.", "Microsoft.AspNetCore.", "Npgsql.EntityFrameworkCore", "Microsoft.Data.Sqlite", "System."];

    public static void Map(WebApplication app)
    {
        var sdks = app.Services.GetRequiredService<SdkService>();
        var nuget = app.Services.GetRequiredService<NuGetService>();
        var projects = app.Services.GetRequiredService<ProjectService>();
        var runner = app.Services.GetRequiredService<Runner>();
        var db = app.Services.GetRequiredService<DbService>();
        var docker = app.Services.GetRequiredService<DockerService>();
        var code = app.Services.GetRequiredService<CodeService>();
        var prefs = app.Services.GetRequiredService<PreferencesService>();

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

        var api = app.MapGroup("/api");

        // ───────────────────────── app ─────────────────────────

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

        // ───────────────────────── projects ─────────────────────────

        api.MapGet("/projects", () => projects.List());

        api.MapPost("/projects", async (CreateProject r, CancellationToken ct) =>
            await projects.CreateAsync(r.Name, r.Template ?? "hello", r.Sdk, ct));

        api.MapGet("/projects/{name}", (string name) => new
        {
            info = projects.Get(name),
            files = projects.Files(name),
            packages = projects.Packages(name),
            singleFile = ProjectService.IsSingleFile(projects.Dir(name)),
            running = runner.IsRunning(name),
        });

        api.MapDelete("/projects/{name}", async (string name) =>
        {
            runner.Stop(name);
            await runner.ChangeAsync(name, () => code.RemoveAsync(name, () => projects.Delete(name)));
            return Results.NoContent();
        });

        api.MapPost("/projects/{name}/rename", async (string name, RenameRequest r) =>
        {
            ProjectInfo? renamed = null;
            await runner.ChangeAsync(name, () => code.RemoveAsync(name, () => renamed = projects.Rename(name, r.To)));
            return renamed;
        });
        // sharing: the native window uses the system file dialogs; --browser mode writes to the Exports folder and takes a path
        api.MapPost("/projects/{name}/export", (string name, DesktopShell shell) =>
        {
            projects.Get(name);
            var target = shell.Window is null ? Path.Combine(Paths.Exports, $"{name}-{DateTime.Now:yyyyMMdd-HHmmss}.zip") : shell.SaveZip(name + ".zip");
            if (target is null) return new { cancelled = true, path = (string?)null };
            projects.Export(name, target);
            return new { cancelled = false, path = (string?)target };
        });
        api.MapPost("/projects/import", (ImportRequest r, DesktopShell shell) =>
        {
            var path = string.IsNullOrWhiteSpace(r.Path) ? shell.OpenZip() : r.Path.Trim().Trim('"');
            return path is null ? Results.Ok(new { cancelled = true }) : Results.Ok(new { cancelled = false, name = projects.Import(path).Name });
        });
        api.MapPost("/projects/{name}/duplicate", (string name) => projects.Duplicate(name));
        api.MapPost("/projects/{name}/clean", async (string name) =>
        {
            await runner.StopWarmAsync(name);
            projects.Clean(name);
            return Results.NoContent();
        });
        api.MapPut("/projects/{name}/settings", async (string name, ProjectService.SettingsPatch p) =>
        {
            if (p.Sdk is not null) await runner.StopWarmAsync(name); // switching SDK deletes the build output
            return projects.UpdateSettings(name, p);
        });
        api.MapGet("/projects/{name}/history", (string name) => runner.History(name));
        api.MapGet("/projects/{name}/baseline", (string name) => new { baseline = runner.Baseline(name) });
        api.MapPut("/projects/{name}/baseline", (string name, BaselineRequest r) => { runner.SetBaseline(name, r.Baseline); return Results.NoContent(); });

        // files
        api.MapGet("/projects/{name}/file", (string name, string path) => new { path, content = projects.Read(name, path) });
        api.MapPut("/projects/{name}/file", (string name, FileWrite r) => { projects.Write(name, r.Path, r.Content ?? ""); return Results.NoContent(); });
        api.MapPost("/projects/{name}/files", (string name, FileWrite r) => { projects.Create(name, r.Path, r.Content); return projects.Files(name); });
        api.MapDelete("/projects/{name}/file", (string name, string path) => { projects.DeleteFile(name, path); return projects.Files(name); });
        api.MapPost("/projects/{name}/file/rename", (string name, FileRename r) => { projects.RenameFile(name, r.From, r.To); return projects.Files(name); });

        // packages
        api.MapGet("/projects/{name}/packages/updates", async (string name, CancellationToken ct) =>
        {
            var info = projects.Get(name);
            // All packages at once: one at a time, each would add its own round trip to nuget.org.
            var updates = await Task.WhenAll(projects.Packages(name).Select(async package =>
            {
                try
                {
                    var latest = NuGetService.NewerVersion(await nuget.VersionsAsync(package.Id, ct), package.Version, AlignedMajor(package.Id, info));
                    return latest is null ? null : new { id = package.Id, latest };
                }
                catch (Exception ex) when (ex is HttpRequestException or ApiException || (ex is TaskCanceledException && !ct.IsCancellationRequested)) { return null; /* offline or not on nuget.org */ }
            }));
            return updates.Where(u => u is not null);
        });

        api.MapPost("/projects/{name}/packages", async (string name, AddPackage r, CancellationToken ct) =>
        {
            var info = projects.Get(name);
            var dir = projects.Dir(name);
            await runner.StopWarmAsync(name);
            var source = ProjectService.BuildFile(dir); // where the package list lives
            var before = await File.ReadAllTextAsync(source, ct);

            var version = r.Version;
            if (string.IsNullOrWhiteSpace(version))
            {
                version = await nuget.LatestAsync(r.Id, AlignedMajor(r.Id, info), ct)
                          ?? throw new ApiException(404, $"Could not find '{r.Id}' on nuget.org (are you offline?).");
            }

            projects.SetPackage(name, r.Id, version);
            projects.EnsureKit(dir);

            // Validate right away so a typo or an incompatible package never leaves the project broken.
            var sdk = sdks.Resolve(info.Sdk);
            var env = new Dictionary<string, string?> { ["DOTNET_ROOT"] = sdk.Root, ["DOTNET_MULTILEVEL_LOOKUP"] = "0" };
            var sw = Stopwatch.StartNew();
            var (code, output) = await Proc.Capture(sdk.Dotnet, ProjectService.RestoreArgs(dir), dir, env, TimeSpan.FromMinutes(3), ct);
            if (code != 0)
            {
                await File.WriteAllTextAsync(source, before, ct);
                projects.EnsureKit(dir);
                var lines = output.Split('\n').Select(l => l.Trim()).Where(l => l.Contains("error", StringComparison.OrdinalIgnoreCase)).Take(4);
                throw new ApiException(422, "Restore failed: " + string.Join(" ", lines.Select(l => l.Contains(": error ") ? l[(l.IndexOf(": error ") + 2)..] : l)));
            }
            return new { id = r.Id, version, restoreMs = sw.ElapsedMilliseconds, packages = projects.Packages(name) };
        });

        api.MapDelete("/projects/{name}/packages/{id}", async (string name, string id) =>
        {
            await runner.StopWarmAsync(name);
            projects.RemovePackage(name, id);
            projects.EnsureKit(projects.Dir(name));
            return projects.Packages(name);
        });

        // ───────────────────────── run ─────────────────────────

        // ───────────────────────── C# language services (Roslyn) ─────────────────────────

        api.MapPost("/projects/{name}/code/open", (string name) =>
        {
            // The build starts once the references are restored; stopping the warm-up stops both.
            _ = runner.WarmAsync(name, ct => code.Open(name, ct));
            return new { ok = true };
        });
        api.MapPost("/projects/{name}/code/complete", async (string name, CodeRequest r, CancellationToken ct) =>
            await code.CompleteAsync(name, r.Path ?? "", r.Text ?? "", r.Offset, r.Trigger, ct));
        api.MapPost("/projects/{name}/code/resolve", async (string name, ResolveRequest r, CancellationToken ct) =>
            await code.ResolveAsync(name, r.Rid, r.Index, ct));
        api.MapPost("/projects/{name}/code/hover", async (string name, CodeRequest r, CancellationToken ct) =>
            await code.HoverAsync(name, r.Path ?? "", r.Text ?? "", r.Offset, ct));
        api.MapPost("/projects/{name}/code/signature", async (string name, CodeRequest r, CancellationToken ct) =>
            await code.SignatureAsync(name, r.Path ?? "", r.Text ?? "", r.Offset, ct));
        api.MapPost("/projects/{name}/code/format", async (string name, CodeRequest r, CancellationToken ct) =>
            await code.FormatAsync(name, r.Path ?? "", r.Text ?? "", ct));
        api.MapPost("/projects/{name}/code/fixes", async (string name, CodeRequest r, CancellationToken ct) =>
            await code.FixesAsync(name, r.Path ?? "", r.Text ?? "", r.Offset, r.End ?? r.Offset, ct));
        api.MapPost("/projects/{name}/code/diagnostics", async (string name, CodeRequest r, CancellationToken ct) =>
            await code.DiagnosticsAsync(name, r.Path ?? "", r.Text ?? "", ct));

        api.MapPost("/projects/{name}/run", async (HttpContext ctx, string name, RunRequest r) =>
        {
            var session = runner.Start(name, new RunOptions(r.Config, r.TimeoutSec, r.Rebuild));
            using var reg = ctx.RequestAborted.Register(() => session.Cts.Cancel());
            await StreamNdjson(ctx, session.Events.Reader);
        });

        api.MapPost("/projects/{name}/stop", (string name) => new { stopped = runner.Stop(name) });
        api.MapPost("/projects/{name}/stdin", async (string name, StdinRequest r) => new { sent = await runner.SendInputAsync(name, r.Text ?? "", r.Eof) });

        // ───────────────────────── SDKs ─────────────────────────

        api.MapGet("/sdks", () => new { installed = sdks.Installed(), defaultSdk = sdks.Default()?.Version, root = Paths.DotnetRoot });

        api.MapGet("/sdks/available", async (CancellationToken ct) =>
        {
            var (channels, offline) = await sdks.AvailableAsync(ct);
            return new { channels, offline };
        });

        api.MapPost("/sdks/install", async (HttpContext ctx, InstallSdk r) =>
        {
            var channel = Channel.CreateUnbounded<object>();
            _ = Task.Run(async () =>
            {
                try
                {
                    var result = await sdks.InstallAsync(r.Request, r.Preview, s => channel.Writer.TryWrite(new { t = "log", s }),
                        p => channel.Writer.TryWrite(new { t = "progress", phase = p.Phase, bytes = p.Bytes, total = p.Total }), ctx.RequestAborted);
                    channel.Writer.TryWrite(new { t = "done", ok = result.Ok, upToDate = result.UpToDate, installed = sdks.Installed() });
                }
                catch (Exception ex)
                {
                    channel.Writer.TryWrite(new { t = "log", s = ex.Message + "\n" });
                    channel.Writer.TryWrite(new { t = "done", ok = false });
                }
                finally { channel.Writer.TryComplete(); }
            });
            await StreamNdjson(ctx, channel.Reader);
        });

        api.MapDelete("/sdks/{version}", (string version) => { sdks.Uninstall(version); return sdks.Installed(); });

        // ───────────────────────── NuGet ─────────────────────────

        api.MapGet("/nuget/search", async (string? q, bool? pre, CancellationToken ct) =>
        {
            try { return Results.Ok(new { online = true, hits = await nuget.SearchAsync(q ?? "", pre ?? false, ct) }); }
            catch (HttpRequestException) { return Results.Ok(new { online = false, hits = Array.Empty<PackageHit>() }); }
            catch (TaskCanceledException) { return Results.Ok(new { online = false, hits = Array.Empty<PackageHit>() }); }
        });

        api.MapGet("/nuget/{id}/versions", async (string id, CancellationToken ct) => (await nuget.VersionsAsync(id, ct)).Take(60));

        // ───────────────────────── databases ─────────────────────────

        api.MapGet("/db/connections", () => db.All());

        api.MapPost("/db/connections", (AddConnection r) => db.Add(r.Name, r.Provider, r.ConnectionString));
        api.MapDelete("/db/connections/{id}", (string id) => { db.Remove(id); return Results.NoContent(); });
        api.MapPost("/db/test", async (TestRequest r, CancellationToken ct) =>
            r.Id is not null ? await db.TestAsync(r.Id, ct) : await db.TestRawAsync(r.Provider ?? "", r.ConnectionString ?? "", ct));
        api.MapPost("/projects/{name}/explain", async (string name, ExplainRequest r, CancellationToken ct) => await db.ExplainAsync(name, r, ct));
        api.MapPost("/db/explain", async (QueryRequest r, CancellationToken ct) => await db.ExplainConsoleAsync(r.Id ?? "", r.Sql, ct));
        api.MapPost("/db/benchmark", async (QueryRequest r, CancellationToken ct) => await db.BenchmarkAsync(r.Id ?? "", r.Sql, ct));
        api.MapPost("/db/query", async (QueryRequest r, CancellationToken ct) => await db.QueryAsync(r.Id ?? "", r.Sql ?? "", Math.Clamp(r.MaxRows ?? 500, 1, 5000), ct));
        api.MapGet("/db/schema", async (string id, CancellationToken ct) =>
        {
            try { return Results.Ok(await db.SchemaAsync(id, ct)); }
            catch (ApiException) { throw; }
            catch (Exception ex) { return Results.Json(new { error = ex.Message.Split('\n')[0] }, statusCode: 502); }
        });

        api.MapGet("/docker/status", async (CancellationToken ct) => await docker.StatusAsync(ct));
        api.MapGet("/docker/kinds", () => DockerService.Kinds);
        api.MapGet("/docker/containers", async (CancellationToken ct) => await docker.ListAsync(ct));

        api.MapPost("/docker/create", async (HttpContext ctx, CreateContainer r) =>
        {
            var channel = Channel.CreateUnbounded<object>();
            _ = Task.Run(async () =>
            {
                try
                {
                    var conn = await docker.CreateAsync(r.Kind, r.Name ?? "", r.AcceptEula, s => channel.Writer.TryWrite(new { t = "log", s }), ctx.RequestAborted);
                    if (conn is not null && r.Project is not null)
                    {
                        var info = projects.Get(r.Project);
                        projects.UpdateSettings(r.Project, new ProjectService.SettingsPatch(null, null, [.. info.Connections, conn.Id], null));
                    }
                    channel.Writer.TryWrite(new { t = "done", ok = conn is not null, connection = conn });
                }
                catch (Exception ex)
                {
                    channel.Writer.TryWrite(new { t = "log", s = ex.Message + "\n" });
                    channel.Writer.TryWrite(new { t = "done", ok = false });
                }
                finally { channel.Writer.TryComplete(); }
            });
            await StreamNdjson(ctx, channel.Reader);
        });

        api.MapPost("/docker/{container}/{action}", async (string container, string action, CancellationToken ct) =>
        {
            var (ok, output) = await docker.ActAsync(container, action, ct);
            return new { ok, output };
        });
    }

    // ───────────────────────── helpers ─────────────────────────

    static int? AlignedMajor(string packageId, ProjectInfo info) =>
        AlignedPrefixes.Any(p => packageId.StartsWith(p, StringComparison.OrdinalIgnoreCase))
        && int.TryParse(info.Tfm.AsSpan(3, info.Tfm.IndexOf('.') - 3), out var major) ? major : null;

    static async Task StreamNdjson(HttpContext ctx, ChannelReader<object> reader)
    {
        ctx.Response.ContentType = "application/x-ndjson; charset=utf-8";
        ctx.Response.Headers.CacheControl = "no-store";
        ctx.Response.Headers["X-Accel-Buffering"] = "no";
        var body = ctx.Response.Body;
        var newline = "\n"u8.ToArray();
        try
        {
            while (await reader.WaitToReadAsync(ctx.RequestAborted))
            {
                while (reader.TryRead(out var ev))
                {
                    await JsonSerializer.SerializeAsync(body, ev, ev.GetType(), Net.Json, ctx.RequestAborted);
                    await body.WriteAsync(newline, ctx.RequestAborted);
                }
                await body.FlushAsync(ctx.RequestAborted);
            }
        }
        catch (OperationCanceledException) { }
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
public sealed record CreateProject(string? Name, string? Template, string? Sdk);
public sealed record RenameRequest(string To);
public sealed record FileWrite(string Path, string? Content);
public sealed record CodeRequest(string? Path, string? Text, int Offset, string? Trigger, int? End = null);
public sealed record ResolveRequest(int Rid, int Index);
public sealed record FileRename(string From, string To);
public sealed record AddPackage(string Id, string? Version);
public sealed record RunRequest(string? Config, int? TimeoutSec, bool Rebuild);
public sealed record StdinRequest(string? Text, bool Eof);
public sealed record ImportRequest(string? Path);
public sealed record InstallSdk(string Request, bool Preview);
public sealed record BaselineRequest(System.Text.Json.JsonElement? Baseline);
public sealed record AddConnection(string Name, string Provider, string ConnectionString);
public sealed record TestRequest(string? Id, string? Provider, string? ConnectionString);
public sealed record QueryRequest(string Id, string Sql, int? MaxRows);
public sealed record CreateContainer(string Kind, string? Name, bool AcceptEula, string? Project);
