using System.Collections.Concurrent;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Playground.App.Core;

namespace Playground.App.Services;

public sealed class ProjectInfo
{
    public string Name { get; set; } = "";
    public string Template { get; set; } = "blank";
    public string? Sdk { get; set; }
    public string Tfm { get; set; } = "net10.0";
    public string Config { get; set; } = "Release";
    public List<string> Connections { get; set; } = [];
    public string? Args { get; set; }
    public DateTime Created { get; set; } = DateTime.UtcNow;
}

public sealed record ProjectSummary(string Name, string Template, string Tfm, string? Sdk, DateTime Updated);
public sealed record FileEntry(string Path, long Size);
public sealed record PackageRef(string Id, string Version);

public sealed partial class ProjectService(SdkService sdks, NuGetService nuget)
{
    public const string CsprojName = "app.csproj";
    const string MetaName = "playground.json";

    // Held while a project's source of packages is read and rewritten: the editor, the package list and an undo share it.
    readonly Lock projectFiles = new();

    // One per project, held while its settings are changed and while its folder is moved, removed or copied: two changes
    // at once would undo each other, one that finds the folder half gone takes it for another kind of project and writes
    // into it, and a copy could take playground.json half written.
    readonly ConcurrentDictionary<string, Lock> changes = new(StringComparer.OrdinalIgnoreCase);

    Lock Changes(string name) => changes.GetOrAdd(name, _ => new Lock());

    // Held only while playground.json is read or written, so that no request sees it half written.
    readonly Lock metadata = new();

    static readonly HashSet<string> TextExt = new(StringComparer.OrdinalIgnoreCase)
        { ".cs", ".csproj", ".json", ".md", ".txt", ".sql", ".xml", ".props", ".targets", ".razor", ".cshtml", ".html", ".css", ".js", ".yml", ".yaml", ".config", ".csx", ".http" };

    static readonly HashSet<string> HiddenDirs = new(StringComparer.OrdinalIgnoreCase) { "bin", "obj", "node_modules" };

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9 _.\-]{0,47}[A-Za-z0-9_\-]?$")]
    private static partial Regex NameRx();

    // Device names Windows refuses as file or folder names (CON, NUL, COM1, "con.txt", ...).
    [GeneratedRegex(@"^(con|prn|aux|nul|com[1-9]|lpt[1-9])(\..*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex ReservedRx();

    static bool ValidName(string name) => NameRx().IsMatch(name) && !name.EndsWith('.') && !name.EndsWith(' ') && !ReservedRx().IsMatch(name);

    /// <summary>For tests: runs when changed settings are about to be saved.</summary>
    internal Action? BeforeSave;

    // ───────────────────────────── lookup ─────────────────────────────

    public string Dir(string name)
    {
        if (!ValidName(name)) throw new ApiException(400, "Invalid project name.");
        var dir = Path.Combine(Paths.Projects, name);
        if (!Directory.Exists(dir)) throw new ApiException(404, $"Project '{name}' not found.");
        return dir;
    }

    public ProjectInfo Get(string name)
    {
        var meta = Path.Combine(Dir(name), MetaName);
        if (!File.Exists(meta)) throw new ApiException(404, $"'{name}' is not a Playground project.");
        var info = JsonSerializer.Deserialize<ProjectInfo>(ReadMeta(meta), Net.Json) ?? new ProjectInfo();
        info.Name = name;
        return info;
    }

    void Save(ProjectInfo info)
    {
        var meta = Path.Combine(Dir(info.Name), MetaName);
        var json = JsonSerializer.Serialize(info, new JsonSerializerOptions(Net.Json) { WriteIndented = true });
        lock (metadata) File.WriteAllText(meta, json);
    }

    string ReadMeta(string path)
    {
        lock (metadata) return File.ReadAllText(path);
    }

    public List<ProjectSummary> List()
    {
        var list = new List<ProjectSummary>();
        foreach (var dir in Directory.EnumerateDirectories(Paths.Projects))
        {
            var meta = Path.Combine(dir, MetaName);
            if (!File.Exists(meta)) continue;
            try
            {
                var info = JsonSerializer.Deserialize<ProjectInfo>(ReadMeta(meta), Net.Json);
                if (info is null) continue;
                list.Add(new ProjectSummary(Path.GetFileName(dir), info.Template, info.Tfm, info.Sdk, File.GetLastWriteTimeUtc(meta)));
            }
            catch { /* skip unreadable metadata */ }
        }
        return list.OrderByDescending(p => p.Updated).ToList();
    }

    static string AssemblyIdentifier(string name)
    {
        var id = Regex.Replace(name, @"[^A-Za-z0-9_]", "_");
        return char.IsDigit(id[0]) ? "P" + id : id;
    }

    // ───────────────────────────── create / delete / rename ─────────────────────────────

    public async Task<ProjectInfo> CreateAsync(string? name, string templateId, string? sdkVersion, CancellationToken ct)
    {
        var template = Templates.Get(templateId);
        var sdk = sdks.Resolve(sdkVersion);
        var single = template.Id == FileApp.TemplateId;
        if (single) RequireFileApps(sdk);
        if (sdk.Major < template.MinSdk) throw new ApiException(400, $"{template.Name} needs the .NET {template.MinSdk} SDK or later.");

        name = string.IsNullOrWhiteSpace(name) ? template.Name : name.Trim();
        name = Regex.Replace(name, @"[^A-Za-z0-9 _.\-]", "").Trim().Trim('.');
        if (ReservedRx().IsMatch(name)) name += "-project";
        if (name.Length == 0 || !ValidName(name)) name = "Project";
        var unique = name;
        for (var i = 2; Directory.Exists(Path.Combine(Paths.Projects, unique)); i++) unique = $"{name}-{i}";

        var info = new ProjectInfo { Name = unique, Template = template.Id, Sdk = sdk.Version, Tfm = $"net{sdk.Major}.0", Config = "Release" };
        var dir = Path.Combine(Paths.Projects, unique);
        Directory.CreateDirectory(dir);

        // Resolve package versions in parallel; fall back to a floating range when offline.
        var packages = await Task.WhenAll(template.Packages.Select(async p =>
        {
            var v = await nuget.LatestAsync(p.Id, p.Aligned ? sdk.Major : null, ct);
            return new PackageRef(p.Id, v ?? (p.Aligned ? $"{sdk.Major}.*" : "*"));
        }));

        foreach (var (file, content) in template.Files)
            await File.WriteAllTextAsync(Path.Combine(dir, file), content.Replace("\r\n", "\n"), ct);

        if (!single) await File.WriteAllTextAsync(Path.Combine(dir, CsprojName), RenderCsproj(unique, info.Tfm, packages), ct);
        WriteGlobalJson(dir, sdk);
        Save(info);
        EnsureKit(dir);
        await File.WriteAllTextAsync(Path.Combine(dir, ".gitignore"), "bin/\nobj/\n.pg/\ndata.db*\n", ct);
        return info;
    }

    public void Delete(string name)
    {
        using var held = Changes(name).EnterScope();
        var dir = Dir(name);
        Directory.Delete(dir, true);
    }

    public ProjectInfo Rename(string name, string to)
    {
        using var held = Changes(name).EnterScope();
        var dir = Dir(name);
        to = to.Trim();
        if (!ValidName(to)) throw new ApiException(400, "Invalid project name.");
        var target = Path.Combine(Paths.Projects, to);
        if (Directory.Exists(target)) throw new ApiException(409, "A project with that name already exists.");
        Directory.Move(dir, target);

        var info = Get(to);
        info.Name = to;
        Save(info);
        SetAssemblyName(target, to);
        CleanBuild(target); // absolute paths inside obj/ would point at the old folder
        return info;
    }

    public ProjectInfo Duplicate(string name)
    {
        using var held = Changes(name).EnterScope();
        var src = Dir(name);
        var baseName = Regex.Replace(name, @"-copy(-\d+)?$", "") + "-copy";
        var unique = baseName;
        for (var i = 2; Directory.Exists(Path.Combine(Paths.Projects, unique)); i++) unique = $"{baseName}-{i}";
        var dst = Path.Combine(Paths.Projects, unique);
        CopyDir(src, dst);
        var info = Get(unique);
        info.Name = unique;
        info.Created = DateTime.UtcNow;
        Save(info);
        SetAssemblyName(dst, unique);
        return info;
    }

    /// <summary>Names the assembly after the project. The metadata must already hold the new name.</summary>
    void SetAssemblyName(string dir, string name)
    {
        if (IsSingleFile(dir)) { EnsureKit(dir); return; }
        try
        {
            SetCsprojProperty(dir, "AssemblyName", AssemblyIdentifier(name));
            SetCsprojProperty(dir, "RootNamespace", AssemblyIdentifier(name));
        }
        // The folder has already moved or been copied: a project file nobody can read stays as it is, for its owner to fix.
        catch (Exception ex) when (ex is System.Xml.XmlException or InvalidOperationException) { }
    }

    static void CopyDir(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (var f in Directory.EnumerateFiles(src))
        {
            var n = Path.GetFileName(f);
            if (n is "history.jsonl") continue;
            File.Copy(f, Path.Combine(dst, n));
        }
        foreach (var d in Directory.EnumerateDirectories(src))
        {
            var n = Path.GetFileName(d);
            if (HiddenDirs.Contains(n) || n == ".pg") continue;
            CopyDir(d, Path.Combine(dst, n));
        }
    }

    public void CleanBuild(string dir)
    {
        foreach (var sub in new[] { "bin", "obj", Path.Combine(".pg", "bin"), Path.Combine(".pg", "build.hash") })
        {
            var p = Path.Combine(dir, sub);
            try
            {
                if (Directory.Exists(p)) Directory.Delete(p, true);
                else if (File.Exists(p)) File.Delete(p);
            }
            catch { }
        }
    }

    public void Clean(string name) => CleanBuild(Dir(name));

    // ───────────────────────────── settings ─────────────────────────────

    public sealed record SettingsPatch(string? Sdk, string? Config, List<string>? Connections, string? Args);

    public ProjectInfo UpdateSettings(string name, SettingsPatch patch)
    {
        using var held = Changes(name).EnterScope();
        var info = Get(name);
        var dir = Dir(name);
        if (patch.Config is { } cfg)
        {
            if (cfg is not ("Release" or "Debug")) throw new ApiException(400, "Configuration must be Release or Debug.");
            info.Config = cfg;
        }
        if (patch.Connections is { } cons) info.Connections = cons.Distinct().ToList();
        if (patch.Args is not null) info.Args = string.IsNullOrWhiteSpace(patch.Args) ? null : patch.Args;
        var single = IsSingleFile(dir);
        if (patch.Sdk is { } v && v != info.Sdk)
        {
            var sdk = sdks.Find(v) ?? throw new ApiException(404, $"SDK {v} is not installed.");
            if (single) RequireFileApps(sdk);
            info.Sdk = sdk.Version;
            info.Tfm = $"net{sdk.Major}.0";
            if (!single) SetCsprojProperty(dir, "TargetFramework", info.Tfm);
            WriteGlobalJson(dir, sdk);
            CleanBuild(dir);
        }
        BeforeSave?.Invoke();
        Save(info);
        if (single) EnsureKit(dir); // the target framework is in the managed props, written from the metadata
        return info;
    }

    /// <summary>Adds a database to the ones the project runs with.</summary>
    public void LinkDatabase(string name, string connectionId)
    {
        using var held = Changes(name).EnterScope(); // the list is read and written back: no save may land in between
        var info = Get(name);
        UpdateSettings(name, new SettingsPatch(null, null, [.. info.Connections, connectionId], null));
    }

    /// <summary>Takes a database out of every project that runs with it.</summary>
    public void UnlinkDatabase(string connectionId)
    {
        foreach (var name in List().Select(p => p.Name).Where(ValidName)) // any other folder cannot be opened or run
        {
            using var held = Changes(name).EnterScope(); // read and written back, as in LinkDatabase
            var linked = Get(name).Connections;
            if (linked.Contains(connectionId)) UpdateSettings(name, new SettingsPatch(null, null, [.. linked.Where(id => id != connectionId)], null));
        }
    }

    static void WriteGlobalJson(string dir, SdkInfo sdk)
    {
        var json = $$"""
            {
              "sdk": {
                "version": "{{sdk.Version}}",
                "rollForward": "latestPatch",
                "allowPrerelease": {{(sdk.Preview ? "true" : "false")}}
              }
            }
            """;
        File.WriteAllText(Path.Combine(dir, "global.json"), json);
    }

    // ───────────────────────────── files ─────────────────────────────

    public List<FileEntry> Files(string name)
    {
        var dir = Dir(name);
        var list = new List<FileEntry>();
        var single = IsSingleFile(dir);
        Walk(dir, "");
        return list.OrderBy(f => f.Path.Contains('/') ? 1 : 0).ThenBy(f => f.Path, StringComparer.OrdinalIgnoreCase).ToList();

        void Walk(string current, string rel)
        {
            foreach (var f in Directory.EnumerateFiles(current))
            {
                var n = Path.GetFileName(f);
                if (n == MetaName || !TextExt.Contains(Path.GetExtension(n))) continue;
                if (single && rel.Length == 0 && n == FileApp.PropsName) continue;
                list.Add(new FileEntry(rel + n, new FileInfo(f).Length));
            }
            foreach (var d in Directory.EnumerateDirectories(current))
            {
                var n = Path.GetFileName(d);
                if (n.StartsWith('.') || HiddenDirs.Contains(n)) continue;
                Walk(d, rel + n + "/");
            }
        }
    }

    string FilePath(string name, string rel)
    {
        var dir = Dir(name);
        var full = Paths.Inside(dir, rel);
        var relNorm = Path.GetRelativePath(dir, full).Replace('\\', '/');
        var first = relNorm.Split('/')[0];
        if (first.StartsWith('.') || HiddenDirs.Contains(first) || relNorm == MetaName
            || (relNorm.Equals(FileApp.PropsName, StringComparison.OrdinalIgnoreCase) && IsSingleFile(dir)))
            throw new ApiException(400, "That file is managed by Playground.");
        return full;
    }

    public string Read(string name, string rel)
    {
        var f = FilePath(name, rel);
        if (!File.Exists(f)) throw new ApiException(404, "File not found.");
        if (new FileInfo(f).Length > 5_000_000) throw new ApiException(413, "File is too large to edit here.");
        return File.ReadAllText(f);
    }

    public void Write(string name, string rel, string content)
    {
        var f = FilePath(name, rel);
        if (!File.Exists(f)) RefuseSecondSource(Dir(name), f);
        Directory.CreateDirectory(Path.GetDirectoryName(f)!);
        lock (projectFiles) File.WriteAllText(f, content.Replace("\r\n", "\n"), new UTF8Encoding(false));
        File.SetLastWriteTimeUtc(Path.Combine(Dir(name), MetaName), DateTime.UtcNow);
    }

    public void Create(string name, string rel, string? content)
    {
        var f = FilePath(name, rel);
        if (File.Exists(f)) throw new ApiException(409, "A file with that name already exists.");
        if (!TextExt.Contains(Path.GetExtension(f))) throw new ApiException(400, "Use a text extension such as .cs, .sql, .json or .md.");
        Write(name, rel, content ?? DefaultContent(rel));
    }

    static string DefaultContent(string rel) => Path.GetExtension(rel).ToLowerInvariant() switch
    {
        ".cs" => $"namespace {AssemblyIdentifier(Path.GetFileNameWithoutExtension(rel))}Demo;\n\npublic static class {AssemblyIdentifier(Path.GetFileNameWithoutExtension(rel))}\n{{\n}}\n",
        _ => "",
    };

    public void DeleteFile(string name, string rel)
    {
        var f = FilePath(name, rel);
        if (rel.Replace('\\', '/') == CsprojName) throw new ApiException(400, "The project file cannot be deleted.");
        if (IsSingleSource(Dir(name), f)) throw new ApiException(400, $"{FileApp.Entry} is the whole program: it cannot be deleted.");
        if (File.Exists(f)) File.Delete(f);
        else if (Directory.Exists(f)) Directory.Delete(f, true);
        else throw new ApiException(404, "File not found.");
    }

    public void RenameFile(string name, string from, string to)
    {
        var a = FilePath(name, from);
        var b = FilePath(name, to);
        if (from == CsprojName) throw new ApiException(400, "The project file cannot be renamed.");
        if (IsSingleSource(Dir(name), a)) throw new ApiException(400, $"{FileApp.Entry} is the whole program: it cannot be renamed.");
        if (File.Exists(b) || Directory.Exists(b)) throw new ApiException(409, "Target already exists.");
        RefuseSecondSource(Dir(name), b);
        Directory.CreateDirectory(Path.GetDirectoryName(b)!);
        if (File.Exists(a)) File.Move(a, b);
        else if (Directory.Exists(a)) Directory.Move(a, b);
        else throw new ApiException(404, "File not found.");
    }

    // ───────────────────────────── csproj & packages ─────────────────────────────

    static string RenderCsproj(string name, string tfm, IEnumerable<PackageRef> packages)
    {
        var id = AssemblyIdentifier(name);
        var sb = new StringBuilder();
        sb.Append($$"""
            <Project Sdk="Microsoft.NET.Sdk">

              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <TargetFramework>{{tfm}}</TargetFramework>
                <AssemblyName>{{id}}</AssemblyName>
                <RootNamespace>{{id}}</RootNamespace>
                <Nullable>enable</Nullable>
                <ImplicitUsings>enable</ImplicitUsings>
                <LangVersion>latest</LangVersion>
                <!-- Playground tuning: faster builds, steadier benchmarks -->
                <UseAppHost>false</UseAppHost>
                <EnableNETAnalyzers>false</EnableNETAnalyzers>
                <RunAnalyzersDuringBuild>false</RunAnalyzersDuringBuild>
                <SatelliteResourceLanguages>en</SatelliteResourceLanguages>
                <ConcurrentGarbageCollection>false</ConcurrentGarbageCollection>
                <TieredPGO>true</TieredPGO>
                <NoWarn>$(NoWarn);CS8981;NU1701;NETSDK1138;NU1902;NU1903</NoWarn>
              </PropertyGroup>

              <!-- Playground Kit (Pg.Bench, Pg.Time, .Dump(), SQL profiling). Managed by the app. -->
              <ItemGroup>
                <Compile Include=".pg/**/*.cs" />
                <Using Include="Playground" />
              </ItemGroup>

              <ItemGroup Label="Packages">

            """);
        foreach (var p in packages) sb.Append($"    <PackageReference Include=\"{p.Id}\" Version=\"{p.Version}\" />\n");
        sb.Append("  </ItemGroup>\n\n</Project>\n");
        return sb.ToString();
    }

    public static bool IsSingleFile(string dir)
        => !File.Exists(Path.Combine(dir, CsprojName)) && File.Exists(Path.Combine(dir, FileApp.Entry));

    /// <summary>What dotnet is asked to restore and build; it also holds the package list.</summary>
    public static string BuildFile(string dir) => Path.Combine(dir, IsSingleFile(dir) ? FileApp.Entry : CsprojName);

    /// <summary>A restore is needed when this file is newer than the last one. Call <see cref="EnsureKit"/> first.</summary>
    public static string DefinitionFile(string dir) => Path.Combine(dir, IsSingleFile(dir) ? FileApp.PropsName : CsprojName);

    /// <summary>The build file and, for a file-based app, where to leave obj/: by default it goes to the user's app data.</summary>
    public static string[] BuildFileArgs(string dir)
        => IsSingleFile(dir) ? [BuildFile(dir), $"--artifacts-path={Path.Combine(dir, "obj", "file")}"] : [BuildFile(dir)];

    // SDK 10.0.100 takes "--nologo" on a restore of a file-based app for a project file.
    public static string[] RestoreArgs(string dir)
        => ["restore", .. BuildFileArgs(dir), .. IsSingleFile(dir) ? Array.Empty<string>() : ["--nologo"], "-v", "q", "-p:NuGetAudit=false"];

    public static string AssetsFile(string dir, int sdkMajor)
        => !IsSingleFile(dir) ? Path.Combine(dir, "obj", "project.assets.json")
            : sdkMajor > FileApp.MinSdk ? Path.Combine(dir, "obj", "file", "obj", FileApp.Entry, "project.assets.json")
            : Path.Combine(dir, "obj", "file", "obj", "project.assets.json");

    static void RequireFileApps(SdkInfo? sdk)
    {
        if (!(sdk?.Major >= FileApp.MinSdk))
            throw new ApiException(400, "A single-file project needs the .NET 10 SDK or later. Install one from the SDKs panel.");
    }

    static bool IsSingleSource(string dir, string file)
        => IsSingleFile(dir) && Path.GetRelativePath(dir, file).Equals(FileApp.Entry, StringComparison.OrdinalIgnoreCase);

    static void RefuseSecondSource(string dir, string file)
    {
        if (IsSingleFile(dir) && Path.GetExtension(Path.TrimEndingDirectorySeparator(file)).ToLowerInvariant() is ".cs" or ".csproj")
            throw new ApiException(400, $"A single-file project keeps all its C# in {FileApp.Entry}. Use another template for more files.");
    }

    XDocument LoadCsproj(string dir) => XDocument.Load(Path.Combine(dir, CsprojName), LoadOptions.PreserveWhitespace);

    void SetCsprojProperty(string dir, string prop, string value)
    {
        using var held = projectFiles.EnterScope();
        var path = Path.Combine(dir, CsprojName);
        var doc = XDocument.Load(path, LoadOptions.PreserveWhitespace);
        var group = doc.Root!.Elements("PropertyGroup").First();
        var el = group.Element(prop);
        if (el is null) group.Add(new XElement(prop, value));
        else el.Value = value;
        SaveCsproj(doc, dir);
    }

    /// <summary>Writes the project file back in its own format: its encoding and line endings, and no BOM or XML declaration it did not have.</summary>
    static void SaveCsproj(XDocument doc, string dir)
    {
        var path = Path.Combine(dir, CsprojName);
        string current;
        Encoding encoding;
        using (var reader = new StreamReader(path, new UTF8Encoding(false))) // a BOM, if there is one, names the encoding
        {
            current = reader.ReadToEnd();
            encoding = reader.CurrentEncoding;
        }
        var settings = new XmlWriterSettings
        {
            Encoding = encoding,
            OmitXmlDeclaration = doc.Declaration is null,
            NewLineChars = current.Contains("\r\n") ? "\r\n" : "\n",
            Indent = true, // what XDocument.Save(path) did: only elements without whitespace of their own are indented
        };
        Replace(path, temp =>
        {
            using var writer = XmlWriter.Create(temp, settings);
            doc.Save(writer);
        });
    }

    /// <summary>
    /// Writes a copy in .pg/ and renames it over the file, so that a write cut short leaves the old contents whole.
    /// The copy starts as one of the file, which brings its mode and, on macOS, its extended attributes and access
    /// list. The file is written in place instead when it is a link, which only the system knows for sure how to
    /// follow, or when the system allows no copy or refuses the rename.
    /// </summary>
    internal static void Replace(string path, Action<string> write)
    {
        if (new FileInfo(path).LinkTarget is not null) { write(path); return; }
        // Writes nothing: a file that could not be written over in place is refused here, not renamed away.
        new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete).Dispose();
        var pg = Path.Combine(Path.GetDirectoryName(path)!, ".pg");
        var temp = Path.Combine(pg, $"{Path.GetFileName(path)}.{Environment.ProcessId}.tmp");
        try
        {
            try
            {
                Directory.CreateDirectory(pg);
                File.Copy(path, temp, overwrite: true);
                // Windows refuses to rewrite a hidden or system file, so the copy drops those marks while it is written.
                var marks = File.GetAttributes(temp);
                if (OperatingSystem.IsWindows()) File.SetAttributes(temp, FileAttributes.Normal);
                write(temp);
                if (OperatingSystem.IsWindows()) File.SetAttributes(temp, marks);
            }
            // Only a refusal: after any other failure, such as a full disk, the file is left alone.
            catch (UnauthorizedAccessException) { write(path); return; }

            try { File.Move(temp, path, overwrite: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { write(path); }
        }
        // The copy carries the file's access list, which may forbid removing it: the file is saved either way.
        finally
        {
            try { File.Delete(temp); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>Leaves a reference without a version, single-file or csproj.</summary>
    void RemoveVersion(string name, string id)
    {
        using var held = projectFiles.EnterScope();
        var dir = Dir(name);
        if (IsSingleFile(dir))
        {
            var lines = File.ReadAllText(Path.Combine(dir, FileApp.Entry)).Split('\n');
            var tried = Array.FindIndex(lines, l => l.TrimStart().StartsWith($"#:package {id}@", StringComparison.OrdinalIgnoreCase));
            if (tried < 0) return;
            lines[tried] = lines[tried][..lines[tried].IndexOf('@')];
            Write(name, FileApp.Entry, string.Join('\n', lines));
            return;
        }
        var doc = LoadCsproj(dir);
        foreach (var reference in doc.Descendants("PackageReference")
                     .Where(e => string.Equals((string?)e.Attribute("Include"), id, StringComparison.OrdinalIgnoreCase)))
            reference.SetAttributeValue("Version", null);
        SaveCsproj(doc, dir);
    }

    public List<PackageRef> Packages(string name) => PackagesIn(Dir(name));

    List<PackageRef> PackagesIn(string dir)
    {
        if (IsSingleFile(dir)) return FileApp.Packages(File.ReadAllText(Path.Combine(dir, FileApp.Entry)));
        var doc = LoadCsproj(dir);
        return doc.Descendants("PackageReference")
            .Select(e => new PackageRef((string?)e.Attribute("Include") ?? "", (string?)e.Attribute("Version") ?? (string?)e.Element("Version") ?? ""))
            .Where(p => p.Id.Length > 0).ToList();
    }

    public void SetPackage(string name, string id, string version)
    {
        using var held = projectFiles.EnterScope();
        if (!NuGetService.IdRx().IsMatch(id)) throw new ApiException(400, "Invalid package id.");
        if (!Regex.IsMatch(version, @"^[0-9A-Za-z.\-+*\[\](), ]{1,64}$")) throw new ApiException(400, "Invalid version.");
        var dir = Dir(name);
        if (IsSingleFile(dir))
        {
            Write(name, FileApp.Entry, FileApp.WithPackage(File.ReadAllText(Path.Combine(dir, FileApp.Entry)), id, version));
            return;
        }
        var doc = LoadCsproj(dir);
        var existing = doc.Descendants("PackageReference")
            .FirstOrDefault(e => string.Equals((string?)e.Attribute("Include"), id, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            existing.SetAttributeValue("Version", version);
            existing.Element("Version")?.Remove();
        }
        else
        {
            var group = doc.Root!.Elements("ItemGroup").FirstOrDefault(g => (string?)g.Attribute("Label") == "Packages")
                        ?? new XElement("ItemGroup", new XAttribute("Label", "Packages"));
            if (group.Parent is null) doc.Root!.Add(group);
            group.Add(new XText("  "), new XElement("PackageReference", new XAttribute("Include", id), new XAttribute("Version", version)), new XText("\n  "));
        }
        SaveCsproj(doc, dir);
    }

    public void RemovePackage(string name, string id)
    {
        using var held = projectFiles.EnterScope();
        var dir = Dir(name);
        if (IsSingleFile(dir))
        {
            var source = File.ReadAllText(Path.Combine(dir, FileApp.Entry));
            var without = FileApp.WithoutPackage(source, id);
            if (without == source) throw new ApiException(404, "Package not referenced.");
            Write(name, FileApp.Entry, without);
            return;
        }
        var doc = LoadCsproj(dir);
        var found = doc.Descendants("PackageReference")
            .Where(e => string.Equals((string?)e.Attribute("Include"), id, StringComparison.OrdinalIgnoreCase)).ToList();
        if (found.Count == 0) throw new ApiException(404, "Package not referenced.");
        foreach (var e in found) e.Remove();
        SaveCsproj(doc, dir);
    }

    // ───────────────────────────── kit ─────────────────────────────

    /// <summary>Copies the Playground Kit into the project (.pg/) when missing or outdated. Returns true when anything changed.</summary>
    public bool EnsureKit(string dir)
    {
        lock (KitGate) return SyncKit(dir);
    }

    /// <summary>The build, the language service and a package change can all get here at once.</summary>
    static readonly Lock KitGate = new();

    bool SyncKit(string dir)
    {
        var pg = Path.Combine(dir, ".pg");
        Directory.CreateDirectory(pg);
        var changed = Sync(Path.Combine(pg, "Pg.cs"), ReadKit("Pg.cs"));
        if (IsSingleFile(dir))
        {
            var project = Path.GetFileName(dir);
            changed |= Sync(Path.Combine(dir, FileApp.PropsName),
                FileApp.Props(AssemblyIdentifier(project), Get(project).Tfm, File.ReadAllText(Path.Combine(dir, FileApp.Entry))));
        }

        var needsEf = PackagesIn(dir).Select(p => p.Id)
            .Any(id => id.StartsWith("Microsoft.EntityFrameworkCore", StringComparison.OrdinalIgnoreCase)
                    || id.EndsWith("EntityFrameworkCore.PostgreSQL", StringComparison.OrdinalIgnoreCase)
                    || id.Contains("EntityFrameworkCore", StringComparison.OrdinalIgnoreCase));
        var ef = Path.Combine(pg, "PgEf.cs");
        if (needsEf) changed |= Sync(ef, ReadKit("PgEf.cs"));
        else if (File.Exists(ef)) { File.Delete(ef); changed = true; }
        return changed;

        static bool Sync(string path, string content)
        {
            if (File.Exists(path) && File.ReadAllText(path) == content) return false;
            File.WriteAllText(path, content, new UTF8Encoding(false));
            return true;
        }
    }

    static string ReadKit(string file)
    {
        using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("kit/" + file)
                      ?? throw new InvalidOperationException($"Kit resource {file} missing.");
        using var r = new StreamReader(s, Encoding.UTF8);
        return r.ReadToEnd().Replace("\r\n", "\n");
    }
}
