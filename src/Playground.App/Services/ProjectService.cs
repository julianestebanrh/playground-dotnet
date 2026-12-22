using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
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

    static readonly HashSet<string> TextExt = new(StringComparer.OrdinalIgnoreCase)
        { ".cs", ".csproj", ".json", ".md", ".txt", ".sql", ".xml", ".props", ".targets", ".razor", ".cshtml", ".html", ".css", ".js", ".yml", ".yaml", ".config", ".csx", ".http" };

    static readonly HashSet<string> HiddenDirs = new(StringComparer.OrdinalIgnoreCase) { "bin", "obj", "node_modules" };

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9 _.\-]{0,47}[A-Za-z0-9_\-]?$")]
    private static partial Regex NameRx();

    // Device names Windows refuses as file or folder names (CON, NUL, COM1, "con.txt", ...).
    [GeneratedRegex(@"^(con|prn|aux|nul|com[1-9]|lpt[1-9])(\..*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex ReservedRx();

    static bool ValidName(string name) => NameRx().IsMatch(name) && !name.EndsWith('.') && !name.EndsWith(' ') && !ReservedRx().IsMatch(name);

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
        var info = JsonSerializer.Deserialize<ProjectInfo>(File.ReadAllText(meta), Net.Json) ?? new ProjectInfo();
        info.Name = name;
        return info;
    }

    void Save(ProjectInfo info)
    {
        var meta = Path.Combine(Dir(info.Name), MetaName);
        File.WriteAllText(meta, JsonSerializer.Serialize(info, new JsonSerializerOptions(Net.Json) { WriteIndented = true }));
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
                var info = JsonSerializer.Deserialize<ProjectInfo>(File.ReadAllText(meta), Net.Json);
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

        await File.WriteAllTextAsync(Path.Combine(dir, CsprojName), RenderCsproj(unique, info.Tfm, packages), ct);
        WriteGlobalJson(dir, sdk);
        Save(info);
        EnsureKit(dir);
        await File.WriteAllTextAsync(Path.Combine(dir, ".gitignore"), "bin/\nobj/\n.pg/\ndata.db*\n", ct);
        return info;
    }

    public void Delete(string name)
    {
        var dir = Dir(name);
        Directory.Delete(dir, true);
    }

    public ProjectInfo Rename(string name, string to)
    {
        var dir = Dir(name);
        to = to.Trim();
        if (!ValidName(to)) throw new ApiException(400, "Invalid project name.");
        var target = Path.Combine(Paths.Projects, to);
        if (Directory.Exists(target)) throw new ApiException(409, "A project with that name already exists.");
        Directory.Move(dir, target);

        var info = Get(to);
        info.Name = to;
        Save(info);
        SetCsprojProperty(target, "AssemblyName", AssemblyIdentifier(to));
        SetCsprojProperty(target, "RootNamespace", AssemblyIdentifier(to));
        CleanBuild(target); // absolute paths inside obj/ would point at the old folder
        return info;
    }

    public ProjectInfo Duplicate(string name)
    {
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
        SetCsprojProperty(dst, "AssemblyName", AssemblyIdentifier(unique));
        SetCsprojProperty(dst, "RootNamespace", AssemblyIdentifier(unique));
        return info;
    }

    static void CopyDir(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (var f in Directory.EnumerateFiles(src))
        {
            var n = Path.GetFileName(f);
            if (n is "history.jsonl" or "baseline.json") continue;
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
        var info = Get(name);
        var dir = Dir(name);
        if (patch.Config is { } cfg)
        {
            if (cfg is not ("Release" or "Debug")) throw new ApiException(400, "Configuration must be Release or Debug.");
            info.Config = cfg;
        }
        if (patch.Connections is { } cons) info.Connections = cons.Distinct().ToList();
        if (patch.Args is not null) info.Args = string.IsNullOrWhiteSpace(patch.Args) ? null : patch.Args;
        if (patch.Sdk is { } v && v != info.Sdk)
        {
            var sdk = sdks.Find(v) ?? throw new ApiException(404, $"SDK {v} is not installed.");
            info.Sdk = sdk.Version;
            info.Tfm = $"net{sdk.Major}.0";
            SetCsprojProperty(dir, "TargetFramework", info.Tfm);
            WriteGlobalJson(dir, sdk);
            CleanBuild(dir);
        }
        Save(info);
        return info;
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
        Walk(dir, "");
        return list.OrderBy(f => f.Path.Contains('/') ? 1 : 0).ThenBy(f => f.Path, StringComparer.OrdinalIgnoreCase).ToList();

        void Walk(string current, string rel)
        {
            foreach (var f in Directory.EnumerateFiles(current))
            {
                var n = Path.GetFileName(f);
                if (n == MetaName || !TextExt.Contains(Path.GetExtension(n))) continue;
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
        if (first.StartsWith('.') || HiddenDirs.Contains(first) || relNorm == MetaName)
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
        Directory.CreateDirectory(Path.GetDirectoryName(f)!);
        File.WriteAllText(f, content.Replace("\r\n", "\n"), new UTF8Encoding(false));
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
        if (File.Exists(f)) File.Delete(f);
        else if (Directory.Exists(f)) Directory.Delete(f, true);
        else throw new ApiException(404, "File not found.");
    }

    public void RenameFile(string name, string from, string to)
    {
        var a = FilePath(name, from);
        var b = FilePath(name, to);
        if (from == CsprojName) throw new ApiException(400, "The project file cannot be renamed.");
        if (File.Exists(b) || Directory.Exists(b)) throw new ApiException(409, "Target already exists.");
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

    XDocument LoadCsproj(string dir) => XDocument.Load(Path.Combine(dir, CsprojName), LoadOptions.PreserveWhitespace);

    static void SetCsprojProperty(string dir, string prop, string value)
    {
        var path = Path.Combine(dir, CsprojName);
        var doc = XDocument.Load(path, LoadOptions.PreserveWhitespace);
        var group = doc.Root!.Elements("PropertyGroup").First();
        var el = group.Element(prop);
        if (el is null) group.Add(new XElement(prop, value));
        else el.Value = value;
        doc.Save(path);
    }

    public List<PackageRef> Packages(string name)
    {
        var doc = LoadCsproj(Dir(name));
        return doc.Descendants("PackageReference")
            .Select(e => new PackageRef((string?)e.Attribute("Include") ?? "", (string?)e.Attribute("Version") ?? (string?)e.Element("Version") ?? ""))
            .Where(p => p.Id.Length > 0).ToList();
    }

    public void SetPackage(string name, string id, string version)
    {
        if (!NuGetService.IdRx().IsMatch(id)) throw new ApiException(400, "Invalid package id.");
        if (!Regex.IsMatch(version, @"^[0-9A-Za-z.\-+*\[\](), ]{1,64}$")) throw new ApiException(400, "Invalid version.");
        var dir = Dir(name);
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
        doc.Save(Path.Combine(dir, CsprojName));
    }

    public void RemovePackage(string name, string id)
    {
        var dir = Dir(name);
        var doc = LoadCsproj(dir);
        var found = doc.Descendants("PackageReference")
            .Where(e => string.Equals((string?)e.Attribute("Include"), id, StringComparison.OrdinalIgnoreCase)).ToList();
        if (found.Count == 0) throw new ApiException(404, "Package not referenced.");
        foreach (var e in found) e.Remove();
        doc.Save(Path.Combine(dir, CsprojName));
    }

    // ───────────────────────────── kit ─────────────────────────────

    /// <summary>Copies the Playground Kit into the project (.pg/) when missing or outdated. Returns true when anything changed.</summary>
    public bool EnsureKit(string dir)
    {
        var pg = Path.Combine(dir, ".pg");
        Directory.CreateDirectory(pg);
        var changed = Sync(Path.Combine(pg, "Pg.cs"), ReadKit("Pg.cs"));

        var needsEf = LoadCsproj(dir).Descendants("PackageReference").Select(e => (string?)e.Attribute("Include") ?? "")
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
