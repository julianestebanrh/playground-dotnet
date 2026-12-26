using Playground.App.Core;
using Playground.App.Services;

namespace Playground.App.Api;

/// <summary>NuGet: the packages of a project, and searching nuget.org.</summary>
public static partial class Endpoints
{
    static void MapPackages(RouteGroupBuilder api, NuGetService nuget, ProjectService projects, Runner runner)
    {
        api.MapGet("/projects/{name}/packages/updates", async (string name, CancellationToken ct) =>
        {
            var info = projects.Get(name);
            // All packages at once: one at a time, each would add its own round trip to nuget.org.
            var updates = await Task.WhenAll(projects.Packages(name).Select(async package =>
            {
                try
                {
                    var latest = NuGetService.NewerVersion(await nuget.VersionsAsync(package.Id, ct), package.Version, ProjectService.AlignedMajor(package.Id, info));
                    return latest is null ? null : new { id = package.Id, latest };
                }
                catch (Exception ex) when (ex is HttpRequestException or ApiException || (ex is TaskCanceledException && !ct.IsCancellationRequested)) { return null; /* offline or not on nuget.org */ }
            }));
            return updates.Where(u => u is not null);
        });

        api.MapPost("/projects/{name}/packages", async (string name, AddPackage r, CancellationToken ct) =>
        {
            AddedPackage? added = null;
            await runner.ChangeAsync(name, async () => added = await projects.AddPackageAsync(name, r.Id, r.Version, ct));
            return added;
        });

        api.MapDelete("/projects/{name}/packages/{id}", async (string name, string id) =>
        {
            List<PackageRef> left = [];
            await runner.ChangeAsync(name, () =>
            {
                projects.RemovePackage(name, id);
                projects.EnsureKit(projects.Dir(name));
                left = projects.Packages(name);
                return Task.CompletedTask;
            });
            return left;
        });

        api.MapGet("/nuget/search", async (string? q, bool? pre, CancellationToken ct) =>
        {
            try { return Results.Ok(new { online = true, hits = await nuget.SearchAsync(q ?? "", pre ?? false, ct) }); }
            catch (HttpRequestException) { return Results.Ok(new { online = false, hits = Array.Empty<PackageHit>() }); }
            catch (TaskCanceledException) { return Results.Ok(new { online = false, hits = Array.Empty<PackageHit>() }); }
        });

        api.MapGet("/nuget/{id}/versions", async (string id, CancellationToken ct) => (await nuget.VersionsAsync(id, ct)).Take(60));
    }
}

public sealed record AddPackage(string Id, string? Version);
