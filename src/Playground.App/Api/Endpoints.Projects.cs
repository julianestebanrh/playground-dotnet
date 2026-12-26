using System.Xml;
using Playground.App.Core;
using Playground.App.Services;

namespace Playground.App.Api;

/// <summary>Projects as a whole: create, rename, delete, share, clean and settings.</summary>
public static partial class Endpoints
{
    static void MapProjects(RouteGroupBuilder api, ProjectService projects, Runner runner, CodeService code)
    {
        api.MapGet("/projects", () => projects.List());

        api.MapPost("/projects", async (CreateProject r, CancellationToken ct) =>
            await projects.CreateAsync(r.Name, r.Template ?? "hello", r.Sdk, ct));

        api.MapGet("/projects/{name}", (string name) =>
        {
            var info = projects.Get(name);
            List<PackageRef> packages = [];
            string? problem = null;
            // A project file broken by hand still opens, so that it can be repaired here.
            try { packages = projects.Packages(name); }
            catch (XmlException ex) { problem = $"{ProjectService.CsprojName} cannot be read: {ex.Message}"; }
            return new
            {
                info,
                files = projects.Files(name),
                packages,
                problem,
                singleFile = ProjectService.IsSingleFile(projects.Dir(name)),
                running = runner.IsRunning(name),
            };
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
            await runner.ChangeAsync(name, () => { projects.Clean(name); return Task.CompletedTask; });
            return Results.NoContent();
        });
        api.MapPut("/projects/{name}/settings", async (string name, ProjectService.SettingsPatch p) =>
        {
            // The rest of the settings do not wait: Run reads them from disk, even while a package is being installed.
            if (p.Sdk is null) return projects.UpdateSettings(name, p);
            ProjectInfo? updated = null; // switching SDK deletes the build output
            await runner.ChangeAsync(name, () => { updated = projects.UpdateSettings(name, p); return Task.CompletedTask; });
            return updated;
        });
    }
}

public sealed record CreateProject(string? Name, string? Template, string? Sdk);
public sealed record RenameRequest(string To);
public sealed record ImportRequest(string? Path);
