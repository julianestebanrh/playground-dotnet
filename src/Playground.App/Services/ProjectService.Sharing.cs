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

    // data.db, cache.sqlite3 and their -wal, -shm and -journal companions.
    static readonly Regex LocalDatabase = new(@"\.(db|db3|sqlite|sqlite3)(-wal|-shm|-journal)?$", RegexOptions.IgnoreCase);

    /// <summary>Writes the project's sources. Build output, run history and local databases stay behind.</summary>
    public void Export(string name, string target)
    {
        using var held = Changes(name).EnterScope();
        var files = Shareable(Dir(name), "").ToList();
        if (files.Count > MaxImportEntries || files.Sum(f => new FileInfo(f.Path).Length) > MaxImportBytes)
            throw new ApiException(400, "That project is too large to export: it could not be imported back.");

        var partial = target + ".partial";
        try
        {
            File.Delete(partial);
            using (var zip = ZipFile.Open(partial, ZipArchiveMode.Create))
                foreach (var (path, entry) in files)
                    zip.CreateEntryFromFile(path, entry);
            File.Move(partial, target, overwrite: true);
        }
        finally { File.Delete(partial); }
    }

    static IEnumerable<(string Path, string Entry)> Shareable(string dir, string prefix)
    {
        foreach (var file in Directory.EnumerateFiles(dir))
        {
            var n = Path.GetFileName(file);
            if (LocalDatabase.IsMatch(n)) continue;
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
        string? dir = null;
        try
        {
            using var zip = ZipFile.OpenRead(zipPath);
            if (zip.Entries.Count > MaxImportEntries) throw TooLarge();
            if (zip.GetEntry(CsprojName) is null && (zip.GetEntry(FileApp.Entry) is null || zip.GetEntry(MetaName) is null))
                throw new ApiException(400, $"Not a playground export: {CsprojName} is missing at the top of the zip.");

            var name = Regex.Replace(Path.GetFileNameWithoutExtension(zipPath), @"[^A-Za-z0-9 _.\-]", "").Trim().Trim('.');
            name = Regex.Replace(name, @"-\d{8}-\d{6}$", ""); // the stamp added by --browser exports
            if (name.Length > 40) name = name[..40].Trim();
            if (!ValidName(name)) name = "Imported";
            var unique = name;
            for (var i = 2; Path.Exists(Path.Combine(Paths.Projects, unique)); i++) unique = $"{name}-{i}";

            dir = Path.Combine(Paths.Projects, unique);
            Directory.CreateDirectory(dir);
            var left = MaxImportBytes;
            foreach (var entry in zip.Entries)
            {
                if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\')) continue;
                var target = Paths.Inside(dir, entry.FullName);
                if (Path.GetRelativePath(dir, target).Split(Path.DirectorySeparatorChar).Any(NotShared.Contains)) continue;
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                left -= Extract(entry, target, left);
            }
            var info = Adopt(dir, unique);
            dir = null; // the import succeeded: keep the folder
            return info;
        }
        catch (Exception ex) when (ex is not ApiException)
        {
            throw new ApiException(400, "Could not import that zip: " + ex.Message);
        }
        finally
        {
            if (dir is not null && Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    static ApiException TooLarge() => new(400, "That archive is too large to be a playground project.");

    /// <summary>Writes one entry and returns its real size. The sizes declared in a zip are not to be trusted.</summary>
    static long Extract(ZipArchiveEntry entry, string target, long limit)
    {
        using var source = entry.Open();
        using var file = new FileStream(target, FileMode.CreateNew);
        var buffer = new byte[81920];
        long written = 0;
        int read;
        while ((read = source.Read(buffer)) > 0)
        {
            if ((written += read) > limit) throw TooLarge();
            file.Write(buffer, 0, read);
        }
        return written;
    }

    /// <summary>Makes extracted files a project of this machine: new name, no linked databases, an SDK that exists here.</summary>
    ProjectInfo Adopt(string dir, string name)
    {
        var meta = Path.Combine(dir, MetaName);
        var info = File.Exists(meta) ? JsonSerializer.Deserialize<ProjectInfo>(File.ReadAllText(meta), Net.Json) ?? new ProjectInfo() : new ProjectInfo();
        info.Name = name;
        info.Connections = [];
        if (info.Config is not ("Release" or "Debug")) info.Config = "Release";
        info.Created = DateTime.UtcNow;
        var single = IsSingleFile(dir);
        var usable = sdks.Default();
        if (single)
        {
            if (!(usable?.Major >= FileApp.MinSdk)) usable = sdks.Installed().FirstOrDefault(s => s.Major >= FileApp.MinSdk);
            RequireFileApps(usable); // it would import, then fail to run; Import removes the folder
        }
        var named = sdks.Find(info.Sdk);
        if ((named is null || (single && named.Major < FileApp.MinSdk)) && usable is { } sdk)
        {
            info.Sdk = sdk.Version;
            info.Tfm = $"net{sdk.Major}.0";
            if (!single) SetCsprojProperty(dir, "TargetFramework", info.Tfm);
            WriteGlobalJson(dir, sdk);
        }
        Save(info);
        SetAssemblyName(dir, name);
        EnsureKit(dir);
        return info;
    }
}
