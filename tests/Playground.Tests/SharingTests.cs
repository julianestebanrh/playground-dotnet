using System.IO.Compression;
using Playground.App.Core;
using Playground.App.Services;
using Xunit;

namespace Playground.Tests;

public class ArchiveTests : IDisposable
{
    readonly ProjectService projects = new(new SdkService(), new NuGetService());
    readonly string work = Directory.CreateTempSubdirectory("pg-zip-").FullName;
    readonly List<string> created = [];

    public void Dispose()
    {
        Directory.Delete(work, true);
        foreach (var name in created.Where(n => Directory.Exists(Path.Combine(Paths.Projects, n)))) Directory.Delete(Path.Combine(Paths.Projects, name), true);
    }

    string Seed(string name, params string[] files)
    {
        var dir = Path.Combine(Paths.Projects, name);
        created.Add(name);
        foreach (var f in files.Append(ProjectService.CsprojName))
        {
            var path = Path.Combine(dir, f);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, f == ProjectService.CsprojName ? "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup /></Project>" : "x");
        }
        File.WriteAllText(Path.Combine(dir, "playground.json"), """{"name":"N","template":"hello","sdk":"0.0.1","tfm":"net8.0","config":"Release","connections":["secret-db"]}""");
        return dir;
    }

    string Zip(params (string Name, string Content)[] entries)
    {
        var path = Path.Combine(work, Guid.NewGuid().ToString("N")[..8] + ".zip");
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (name, content) in entries)
        {
            using var writer = new StreamWriter(zip.CreateEntry(name).Open());
            writer.Write(content);
        }
        return path;
    }

    [Fact]
    public void Export_leaves_out_build_output_and_local_data()
    {
        Seed("export-me", "Program.cs", "Models/A.cs", "bin/x.dll", "obj/y.json", ".pg/history.jsonl", "data.db", "data.db-wal");
        var target = Path.Combine(work, "out.zip");

        projects.Export("export-me", target);

        using var zip = ZipFile.OpenRead(target);
        Assert.Equal(["Models/A.cs", "Program.cs", "app.csproj", "playground.json"], zip.Entries.Select(e => e.FullName).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Import_creates_a_new_project_without_overwriting_and_drops_linked_databases()
    {
        Seed("round-trip", "Program.cs");
        var target = Path.Combine(work, "round-trip.zip");
        projects.Export("round-trip", target);

        var info = projects.Import(target);
        created.Add(info.Name);

        Assert.Equal("round-trip-2", info.Name);
        Assert.Empty(info.Connections);
        Assert.True(File.Exists(Path.Combine(Paths.Projects, info.Name, "Program.cs")));
    }

    [Theory]
    [InlineData("../escape.cs")]
    [InlineData("sub/../../escape.cs")]
    public void Import_rejects_entries_that_leave_the_project_and_leaves_nothing_behind(string evil)
    {
        var path = Zip((ProjectService.CsprojName, "<Project />"), (evil, "boom"));

        Assert.Equal(400, Assert.Throws<ApiException>(() => projects.Import(path)).Status);

        var name = Path.GetFileNameWithoutExtension(path);
        Assert.False(Directory.Exists(Path.Combine(Paths.Projects, name)));
        Assert.False(File.Exists(Path.Combine(Paths.Projects, "escape.cs")));
    }

    [Fact]
    public void Import_needs_a_playground_project_in_the_zip()
    {
        var path = Zip(("readme.txt", "hi"));
        Assert.Equal(400, Assert.Throws<ApiException>(() => projects.Import(path)).Status);
        Assert.Equal(404, Assert.Throws<ApiException>(() => projects.Import(Path.Combine(work, "missing.zip"))).Status);
    }
}

public class PackageUpdateTests
{
    static readonly List<string> Versions = ["11.0.0", "10.0.2", "10.0.2-rc.1", "10.0.1", "9.0.5"]; // newest first

    [Theory]
    [InlineData("10.0.1", 10, "10.0.2")]      // aligned with the framework: stays on its major
    [InlineData("9.0.5", null, "11.0.0")]     // not aligned: newest stable
    [InlineData("9.0.5", 10, "10.0.2")]       // aligned and behind the framework
    [InlineData("10.0.2", 10, null)]          // already the newest for this framework
    [InlineData("11.0.0", null, null)]
    [InlineData("10.0.2-rc.1", null, "11.0.0")]
    [InlineData("10.*", 10, null)]            // floating versions update themselves
    public void Suggests_only_a_newer_stable_version(string current, int? alignedMajor, string? expected) =>
        Assert.Equal(expected, NuGetService.NewerVersion(Versions, current, alignedMajor));
}
