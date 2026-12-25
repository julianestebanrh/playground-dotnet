using System.Diagnostics;
using Playground.App.Core;
using Playground.App.Services;

namespace Playground.App.Api;

/// <summary>NuGet: the packages of a project, and searching nuget.org.</summary>
public static partial class Endpoints
{
    static readonly string[] AlignedPrefixes = ["Microsoft.EntityFrameworkCore", "Microsoft.Extensions.", "Microsoft.AspNetCore.", "Npgsql.EntityFrameworkCore", "Microsoft.Data.Sqlite", "System."];

    static void MapPackages(RouteGroupBuilder api, SdkService sdks, NuGetService nuget, ProjectService projects, Runner runner)
    {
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

        api.MapGet("/nuget/search", async (string? q, bool? pre, CancellationToken ct) =>
        {
            try { return Results.Ok(new { online = true, hits = await nuget.SearchAsync(q ?? "", pre ?? false, ct) }); }
            catch (HttpRequestException) { return Results.Ok(new { online = false, hits = Array.Empty<PackageHit>() }); }
            catch (TaskCanceledException) { return Results.Ok(new { online = false, hits = Array.Empty<PackageHit>() }); }
        });

        api.MapGet("/nuget/{id}/versions", async (string id, CancellationToken ct) => (await nuget.VersionsAsync(id, ct)).Take(60));
    }

    static int? AlignedMajor(string packageId, ProjectInfo info) =>
        AlignedPrefixes.Any(p => packageId.StartsWith(p, StringComparison.OrdinalIgnoreCase))
        && int.TryParse(info.Tfm.AsSpan(3, info.Tfm.IndexOf('.') - 3), out var major) ? major : null;
}

public sealed record AddPackage(string Id, string? Version);
