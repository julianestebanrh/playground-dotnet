using System.IO.Compression;
using Playground.App.Core;
using Playground.App.Services;
using Xunit;

namespace Playground.Tests;

public class ArchiveTests : IDisposable
{
    const string Csproj = "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup /></Project>";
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
            File.WriteAllText(path, f == ProjectService.CsprojName ? Csproj : "x");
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
        var path = Zip((ProjectService.CsprojName, Csproj), (evil, "boom"));

        Assert.Equal(400, Assert.Throws<ApiException>(() => projects.Import(path)).Status);

        var name = Path.GetFileNameWithoutExtension(path);
        Assert.False(Directory.Exists(Path.Combine(Paths.Projects, name)));
        Assert.False(File.Exists(Path.Combine(Paths.Projects, "escape.cs")));
    }

    [Fact]
    public void Duplicate_keeps_user_files_named_baseline_json()
    {
        Seed("dup-base", "baseline.json", "Data/baseline.json");
        var copy = projects.Duplicate("dup-base").Name;
        created.Add(copy);
        Assert.True(File.Exists(Path.Combine(Paths.Projects, copy, "baseline.json")));
        Assert.True(File.Exists(Path.Combine(Paths.Projects, copy, "Data", "baseline.json")));
    }

    /// <summary>Offset of a field in the first central directory record.</summary>
    static int Central(byte[] zip, int field) => zip.AsSpan().IndexOf("PK\u0001\u0002"u8) + field;

    [Fact]
    public void Import_answers_400_for_a_damaged_zip()
    {
        var path = Zip((ProjectService.CsprojName, Csproj));
        var bytes = File.ReadAllBytes(path);
        bytes[Central(bytes, 0)] = 0;
        File.WriteAllBytes(path, bytes);

        Assert.Equal(400, Assert.Throws<ApiException>(() => projects.Import(path)).Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Import_never_writes_past_the_size_cap(bool declaresNothing)
    {
        var path = Path.Combine(work, "bomb.zip");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            using var big = zip.CreateEntry("big.txt", CompressionLevel.NoCompression).Open();
            var block = new byte[1024 * 1024];
            for (var i = 0; i < 201; i++) big.Write(block);
        }
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Update))
        using (var writer = new StreamWriter(zip.CreateEntry(ProjectService.CsprojName).Open()))
            writer.Write(Csproj);
        if (declaresNothing)
        {
            var bytes = File.ReadAllBytes(path);
            bytes.AsSpan(Central(bytes, 24), 4).Clear(); // declared uncompressed size of big.txt: 0
            File.WriteAllBytes(path, bytes);
        }

        ProjectInfo? info = null;
        var error = Record.Exception(() => info = projects.Import(path));

        // From 10.0.16 the runtime cuts an entry at its declared size, so a lying zip can import as an empty file.
        // Older runtimes hand over every byte, and counting them is what stops it.
        if (declaresNothing && info is not null)
        {
            created.Add(info.Name);
            Assert.Equal(0, new FileInfo(Path.Combine(Paths.Projects, info.Name, "big.txt")).Length);
            return;
        }
        Assert.Equal(400, Assert.IsType<ApiException>(error).Status);
        Assert.False(Directory.Exists(Path.Combine(Paths.Projects, "bomb")));
    }

    [Theory]
    [InlineData("./bin/a.dll")]
    [InlineData("./.pg/build.hash")]
    [InlineData("src/../.git/config")]
    public void Import_skips_build_output_however_the_entry_is_spelled(string entry)
    {
        var path = Zip((ProjectService.CsprojName, Csproj), (entry, "planted"));
        var info = projects.Import(path);
        created.Add(info.Name);
        var target = Path.GetFullPath(Path.Combine(Paths.Projects, info.Name, entry));
        Assert.False(File.Exists(target) && File.ReadAllText(target) == "planted");
    }

    /// <summary>A project service on a machine whose only SDK is this one, as far as it can tell.</summary>
    ProjectService WithOnlySdk(string version)
    {
        var root = Path.Combine(work, "dotnet-" + version);
        Directory.CreateDirectory(Path.Combine(root, "sdk", version));
        File.WriteAllText(Path.Combine(root, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"), "");
        return new ProjectService(new SdkService([root]), new NuGetService());
    }

    [Fact]
    public void Import_refuses_a_single_file_project_without_the_net_10_sdk_and_leaves_no_folder()
    {
        var path = Zip((FileApp.Entry, "1.Dump();\n"), ("playground.json", """{"template":"single","sdk":"10.0.100","tfm":"net10.0"}"""));

        var error = Assert.Throws<ApiException>(() => WithOnlySdk("8.0.100").Import(path));

        Assert.Equal(400, error.Status);
        Assert.Equal("A single-file project needs the .NET 10 SDK or later. Install one from the SDKs panel.", error.Message);
        Assert.False(Path.Exists(Path.Combine(Paths.Projects, Path.GetFileNameWithoutExtension(path))));
    }

    [Fact]
    public void Import_still_accepts_a_project_with_a_project_file_without_the_net_10_sdk()
    {
        var path = Zip((ProjectService.CsprojName, Csproj));

        var info = WithOnlySdk("8.0.100").Import(path);
        created.Add(info.Name);

        Assert.Equal("8.0.100", info.Sdk);
    }

    [Fact]
    public void Import_only_keeps_a_known_build_configuration()
    {
        var path = Zip((ProjectService.CsprojName, Csproj), ("playground.json", """{"config":"Evil"}"""));
        var info = projects.Import(path);
        created.Add(info.Name);
        Assert.Equal("Release", info.Config);
    }

    [Fact]
    public void Export_leaves_out_every_local_database_file()
    {
        Seed("export-db", "data.db-journal", "cache.sqlite3", "Program.cs");
        var target = Path.Combine(work, "db.zip");
        projects.Export("export-db", target);
        using var zip = ZipFile.OpenRead(target);
        Assert.DoesNotContain(zip.Entries, e => e.Name is "data.db-journal" or "cache.sqlite3");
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
