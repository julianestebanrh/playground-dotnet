using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Xml;
using Playground.App.Core;

namespace Playground.App.Services;

public sealed record AddedPackage(string Id, string Version, long RestoreMs, List<PackageRef> Packages);

/// <summary>Adding a package from nuget.org: the restore is validated at once, and undone when it fails.</summary>
public sealed partial class ProjectService
{
    static readonly string[] AlignedPrefixes = ["Microsoft.EntityFrameworkCore", "Microsoft.Extensions.", "Microsoft.AspNetCore.", "Npgsql.EntityFrameworkCore", "Microsoft.Data.Sqlite", "System."];

    // Adds to one project wait their turn: a restore sees, and judges, only its own package.
    readonly ConcurrentDictionary<string, SemaphoreSlim> adding = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>For tests: runs when the new reference is written and its restore is about to start.</summary>
    internal Action? BeforeRestore;

    /// <summary>The major version a package of the .NET family should stay on for this project, or null for any.</summary>
    public static int? AlignedMajor(string packageId, ProjectInfo info) =>
        AlignedPrefixes.Any(p => packageId.StartsWith(p, StringComparison.OrdinalIgnoreCase))
        && int.TryParse(info.Tfm.AsSpan(3, info.Tfm.IndexOf('.') - 3), out var major) ? major : null;

    /// <param name="version">Null or blank takes the newest stable one that fits the project.</param>
    public async Task<AddedPackage> AddPackageAsync(string name, string id, string? version, CancellationToken ct)
    {
        var info = Get(name);
        var dir = Dir(name);
        var sdk = await sdks.RequireForProjectAsync(info.Sdk, dir); // before anything is written: no restore could check the package
        if (string.IsNullOrWhiteSpace(version))
        {
            version = await nuget.LatestAsync(id, AlignedMajor(id, info), ct)
                      ?? throw new ApiException(404, $"Could not find '{id}' on nuget.org (are you offline?).");
        }

        var gate = adding.GetOrAdd(name, _ => new SemaphoreSlim(1));
        await gate.WaitAsync(ct);
        try
        {
            var source = BuildFile(dir); // where the package list lives
            var before = await File.ReadAllBytesAsync(source, ct); // bytes: a rollback must not lose a BOM
            var previous = Packages(name).FirstOrDefault(p => p.Id.Equals(id, StringComparison.OrdinalIgnoreCase))?.Version;
            SetPackage(name, id, version);
            var written = await File.ReadAllBytesAsync(source, CancellationToken.None);
            var added = false;
            try
            {
                EnsureKit(dir);

                // Validate right away so a typo or an incompatible package never leaves the project broken.
                var env = new Dictionary<string, string?> { ["DOTNET_ROOT"] = sdk.Root, ["DOTNET_MULTILEVEL_LOOKUP"] = "0" };
                BeforeRestore?.Invoke();
                var sw = Stopwatch.StartNew();
                var (code, output) = await Proc.Capture(sdk.Dotnet, RestoreArgs(dir), dir, env, TimeSpan.FromMinutes(3), ct);
                if (code != 0)
                {
                    ct.ThrowIfCancellationRequested(); // the process was killed: that says nothing about the package
                    var lines = output.Split('\n').Select(l => l.Trim()).Where(l => l.Contains("error", StringComparison.OrdinalIgnoreCase)).Take(4);
                    throw new ApiException(422, "Restore failed: " + string.Join(" ", lines.Select(l => l.Contains(": error ") ? l[(l.IndexOf(": error ") + 2)..] : l)));
                }
                // NuGet reads a version as a minimum: when it does not exist, it installs the next one up and only warns.
                // A range or a floating version asks for whichever release fits, so only a plain one can be replaced.
                if (version.IndexOfAny(['[', '(', '*', ',']) < 0 && Replaced(AssetsFile(dir, sdk.Major), id))
                    throw new ApiException(422, $"'{id}' has no version '{version}'. Pick one of its published versions.");
                added = true;
                return new AddedPackage(id, version, sw.ElapsedMilliseconds, Packages(name));
            }
            finally
            {
                // Whatever stopped it, a client that went away included: undone without its token, which is cancelled by then.
                if (!added)
                {
                    try
                    {
                        Undo(name, source, written, before, new PackageRef(id, version), previous);
                        EnsureKit(dir);
                    }
                    // The project may be gone or half typed by now: that must not replace the reason the add failed.
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or XmlException or ApiException)
                    {
                        Console.Error.WriteLine($"Could not undo adding {id} {version} to {name}: {ex.Message}");
                    }
                }
            }
        }
        finally { gate.Release(); }
    }

    /// <summary>Puts the old file back when nobody touched it since; otherwise only takes back this reference.</summary>
    /// <param name="previous">The version referenced before, empty for a reference without one, null for no reference.</param>
    void Undo(string name, string source, byte[] written, byte[] before, PackageRef tried, string? previous)
    {
        lock (projectFiles) // no save or removal can land between the comparison and the write
        {
            if (File.ReadAllBytes(source).AsSpan().SequenceEqual(written)) File.WriteAllBytes(source, before);
            else if (Packages(name).Any(p => p.Id.Equals(tried.Id, StringComparison.OrdinalIgnoreCase) && p.Version == tried.Version))
            {
                if (previous is null) RemovePackage(name, tried.Id);
                else if (previous.Length > 0) SetPackage(name, tried.Id, previous);
                else RemoveVersion(name, tried.Id);
            }
        }
    }

    /// <summary>Whether the restore installed another version of the package than the one asked for (NU1603).</summary>
    static bool Replaced(string assetsFile, string id)
    {
        using var assets = JsonDocument.Parse(File.ReadAllBytes(assetsFile));
        return assets.RootElement.TryGetProperty("logs", out var logs) && logs.EnumerateArray().Any(log =>
            log.TryGetProperty("code", out var code) && code.GetString() == "NU1603"
            && log.TryGetProperty("libraryId", out var library) && string.Equals(library.GetString(), id, StringComparison.OrdinalIgnoreCase));
    }
}
