using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;
using Playground.App.Core;

namespace Playground.App.Services;

/// <summary>Export a project as a zip and import it back.</summary>
public sealed partial class ProjectService
{
    const int MaxImportEntries = 2000;
    const long MaxImportBytes = 200L * 1024 * 1024;

    static readonly HashSet<string> NotShared = new(StringComparer.OrdinalIgnoreCase) { "bin", "obj", "node_modules", ".pg", ".git" };

    /// <summary>Writes the project's sources. Build output, run history and local databases stay behind.</summary>
    public void Export(string name, string target)
    {
        var dir = Dir(name);
        var partial = target + ".partial";
        File.Delete(partial);
        using (var zip = ZipFile.Open(partial, ZipArchiveMode.Create))
            foreach (var (path, entry) in Shareable(dir, ""))
                zip.CreateEntryFromFile(path, entry);
        File.Move(partial, target, overwrite: true);
    }

    static IEnumerable<(string Path, string Entry)> Shareable(string dir, string prefix)
    {
        foreach (var file in Directory.EnumerateFiles(dir))
        {
            var n = Path.GetFileName(file);
            var ext = Path.GetExtension(n).ToLowerInvariant();
            if (ext is ".db" or ".sqlite" or ".db-wal" or ".db-shm") continue;
            if (new FileInfo(file).LinkTarget is not null) continue; // would pack a file from outside the project
            yield return (file, prefix + n);
        }
        foreach (var sub in Directory.EnumerateDirectories(dir))
        {
            var n = Path.GetFileName(sub);
            if (NotShared.Contains(n) || new DirectoryInfo(sub).LinkTarget is not null) continue;
            foreach (var x in Shareable(sub, prefix + n + "/")) yield return x;
        }
    }

    /// <summary>
    /// Creates a new project from an exported zip; never overwrites one. Nothing is built here, but opening the project
    /// (language service) or running it executes whatever its MSBuild files say, so the UI asks for confirmation first.
    /// </summary>
    public ProjectInfo Import(string zipPath)
    {
        if (!File.Exists(zipPath)) throw new ApiException(404, "There is no file at that path.");
        ZipArchive zip;
        try { zip = ZipFile.OpenRead(zipPath); }
        catch (InvalidDataException) { throw new ApiException(400, "That file is not a zip archive."); }

        using (zip)
        {
            if (zip.Entries.Count > MaxImportEntries || zip.Entries.Sum(e => e.Length) > MaxImportBytes)
                throw new ApiException(400, "That archive is too large to be a playground project.");
            if (zip.GetEntry(CsprojName) is null)
                throw new ApiException(400, $"Not a playground export: {CsprojName} is missing at the top of the zip.");

            var name = Regex.Replace(Path.GetFileNameWithoutExtension(zipPath), @"[^A-Za-z0-9 _.\-]", "").Trim().Trim('.');
            name = Regex.Replace(name, @"-\d{8}-\d{6}$", ""); // the stamp added by --browser exports
            if (name.Length > 40) name = name[..40].Trim();
            if (!ValidName(name)) name = "Imported";
            var unique = name;
            for (var i = 2; Directory.Exists(Path.Combine(Paths.Projects, unique)); i++) unique = $"{name}-{i}";

            var dir = Path.Combine(Paths.Projects, unique);
            Directory.CreateDirectory(dir);
            try
            {
                foreach (var entry in zip.Entries)
                {
                    if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\')) continue;
                    if (NotShared.Contains(entry.FullName.Split('/', '\\')[0])) continue;
                    var target = Paths.Inside(dir, entry.FullName);
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    entry.ExtractToFile(target, overwrite: false);
                }
                return Adopt(dir, unique);
            }
            catch (Exception ex)
            {
                Directory.Delete(dir, true);
                if (ex is ApiException) throw;
                throw new ApiException(400, "Could not import that project: " + ex.Message);
            }
        }
    }

    /// <summary>Makes extracted files a project of this machine: new name, no linked databases, an SDK that exists here.</summary>
    ProjectInfo Adopt(string dir, string name)
    {
        var meta = Path.Combine(dir, MetaName);
        var info = File.Exists(meta) ? JsonSerializer.Deserialize<ProjectInfo>(File.ReadAllText(meta), Net.Json) ?? new ProjectInfo() : new ProjectInfo();
        info.Name = name;
        info.Connections = [];
        info.Created = DateTime.UtcNow;
        if (sdks.Find(info.Sdk) is null && sdks.Default() is { } sdk)
        {
            info.Sdk = sdk.Version;
            info.Tfm = $"net{sdk.Major}.0";
            SetCsprojProperty(dir, "TargetFramework", info.Tfm);
            WriteGlobalJson(dir, sdk);
        }
        Save(info);
        SetCsprojProperty(dir, "AssemblyName", AssemblyIdentifier(name));
        SetCsprojProperty(dir, "RootNamespace", AssemblyIdentifier(name));
        EnsureKit(dir);
        return info;
    }
}
