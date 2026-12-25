using Playground.App.Services;

namespace Playground.App.Api;

/// <summary>The files of a project.</summary>
public static partial class Endpoints
{
    static void MapFiles(RouteGroupBuilder api, ProjectService projects)
    {
        api.MapGet("/projects/{name}/file", (string name, string path) => new { path, content = projects.Read(name, path) });
        api.MapPut("/projects/{name}/file", (string name, FileWrite r) => { projects.Write(name, r.Path, r.Content ?? ""); return Results.NoContent(); });
        api.MapPost("/projects/{name}/files", (string name, FileWrite r) => { projects.Create(name, r.Path, r.Content); return projects.Files(name); });
        api.MapDelete("/projects/{name}/file", (string name, string path) => { projects.DeleteFile(name, path); return projects.Files(name); });
        api.MapPost("/projects/{name}/file/rename", (string name, FileRename r) => { projects.RenameFile(name, r.From, r.To); return projects.Files(name); });
    }
}

public sealed record FileWrite(string Path, string? Content);
public sealed record FileRename(string From, string To);
