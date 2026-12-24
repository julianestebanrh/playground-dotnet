using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Playground.App.Services;

/// <summary>
/// A .NET file-based app (<c>dotnet run Program.cs</c>): the "#:" lines that configure it, and the managed
/// Directory.Build.props that gives it what app.csproj gives the other projects.
/// </summary>
public static partial class FileApp
{
    public const string TemplateId = "single";
    public const string Entry = "Program.cs";
    public const string PropsName = "Directory.Build.props";
    public const int MinSdk = 10;

    [GeneratedRegex(@"^\s*#:package\s+(?<id>[^\s@]+)(?:\s*@\s*(?<v>.*?))?\s*$")]
    private static partial Regex PackageLine();

    public static List<PackageRef> Packages(string source)
    {
        var lines = source.Split('\n');
        return Directives(lines).Select(i => PackageLine().Match(lines[i])).Where(m => m.Success)
            .Select(m => new PackageRef(m.Groups["id"].Value, m.Groups["v"].Value)).ToList();
    }

    /// <summary>Changes the package's version in place, or declares it after the other directives.</summary>
    public static string WithPackage(string source, string id, string version)
    {
        var lines = source.Split('\n').ToList();
        var directives = Directives(lines);
        var line = $"#:package {id}@{version}";
        var existing = directives.Where(i => IsPackage(lines[i], id)).ToList();
        if (existing.Count > 0) lines[existing[0]] = line;
        else lines.Insert(directives.Count > 0 ? directives[^1] + 1 : lines[0].StartsWith("#!", StringComparison.Ordinal) ? 1 : 0, line);
        return string.Join('\n', lines);
    }

    public static string WithoutPackage(string source, string id)
    {
        var lines = source.Split('\n').ToList();
        foreach (var i in Directives(lines).Where(i => IsPackage(lines[i], id)).Reverse()) lines.RemoveAt(i);
        return string.Join('\n', lines);
    }

    static bool IsPackage(string line, string id)
        => PackageLine().Match(line) is { Success: true } m && m.Groups["id"].Value.Equals(id, StringComparison.OrdinalIgnoreCase);

    /// <summary>The "#:" lines. C# only takes them before the code, so anything after it is just text.</summary>
    static List<int> Directives(IReadOnlyList<string> lines)
    {
        var found = new List<int>();
        var comment = false;
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i].Trim();
            var plain = !comment && !line.StartsWith("/*", StringComparison.Ordinal);
            // Past the block comments: code can follow one on the same line, and a directive cannot.
            while (comment || line.StartsWith("/*", StringComparison.Ordinal))
            {
                var end = line.IndexOf("*/", comment ? 0 : 2, StringComparison.Ordinal);
                comment = end < 0;
                if (comment) line = "";
                else line = line[(end + 2)..].TrimStart();
                if (comment) break;
            }
            if (plain && line.StartsWith("#:", StringComparison.Ordinal)) found.Add(i);
            else if (line.Length > 0 && !line.StartsWith("//", StringComparison.Ordinal) && !line.StartsWith('#')) break;
        }
        return found;
    }

    /// <summary>
    /// The settings and the Kit. It also names the directives the program has, so this file changes exactly when
    /// a restore may be needed, and not each time the code is saved.
    /// </summary>
    public static string Props(string assembly, string tfm, string source)
    {
        var lines = source.Split('\n');
        var directives = string.Join('\n', Directives(lines).Select(i => lines[i].Trim()));
        var stamp = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(directives)))[..16];
        return $"""
            <!-- Managed by Playground: rewritten when needed. Directives: {stamp} -->
            <Project>

              <PropertyGroup>
                <TargetFramework>{tfm}</TargetFramework>
                <AssemblyName>{assembly}</AssemblyName>
                <RootNamespace>{assembly}</RootNamespace>
                <Nullable>enable</Nullable>
                <ImplicitUsings>enable</ImplicitUsings>
                <LangVersion>latest</LangVersion>
                <!-- File-based apps publish as native AOT by default, which turns off reflection-based JSON. -->
                <PublishAot>false</PublishAot>
                <UseAppHost>false</UseAppHost>
                <EnableNETAnalyzers>false</EnableNETAnalyzers>
                <RunAnalyzersDuringBuild>false</RunAnalyzersDuringBuild>
                <SatelliteResourceLanguages>en</SatelliteResourceLanguages>
                <ConcurrentGarbageCollection>false</ConcurrentGarbageCollection>
                <TieredPGO>true</TieredPGO>
                <NoWarn>$(NoWarn);CS8981;NU1701;NETSDK1138;NU1902;NU1903</NoWarn>
              </PropertyGroup>

              <!-- Playground Kit (Pg.Bench, Pg.Time, .Dump(), SQL profiling). -->
              <ItemGroup>
                <Compile Include="$(MSBuildThisFileDirectory).pg/*.cs" />
                <Using Include="Playground" />
              </ItemGroup>

            </Project>

            """.Replace("\r\n", "\n");
    }
}
