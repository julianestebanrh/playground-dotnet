using System.IO.Compression;
using System.Text.Json;
using Playground.App.Core;
using Playground.App.Services;
using Xunit;

namespace Playground.Tests;

/// <summary>The "#:" lines of a file-based app, which is where its packages live.</summary>
public class FileAppTests
{
    const string Code = "#!/usr/bin/env dotnet\n// about\n#:property LangVersion=latest\n#:package Dapper@2.1.35\n\nvar s = \"\"\"\n#:package Fake@1.0\n\"\"\";\n";

    [Fact]
    public void Lists_only_the_packages_declared_before_the_code()
        => Assert.Equal([new PackageRef("Dapper", "2.1.35")], FileApp.Packages(Code));

    [Fact]
    public void Code_after_a_block_comment_on_the_same_line_ends_the_directives()
    {
        Assert.Equal([new PackageRef("A", "1.0")], FileApp.Packages("/* about */\n/* more\n*/\n#:package A@1.0\n"));
        Assert.Empty(FileApp.Packages("/* x */ var v = @\"\n#:package Fake@1.0\n\";\n"));
        Assert.Empty(FileApp.Packages("/*\n*/ var v = @\"\n#:package Fake@1.0\n\";\n"));
    }

    [Fact]
    public void Adds_a_package_after_the_other_directives()
        => Assert.Equal(Code.Replace("Dapper@2.1.35\n", "Dapper@2.1.35\n#:package Humanizer.Core@2.14.1\n"), FileApp.WithPackage(Code, "Humanizer.Core", "2.14.1"));

    [Fact]
    public void Adds_the_first_package_at_the_top_but_below_a_shebang()
    {
        Assert.Equal("#:package A@1.0\nrun();\n", FileApp.WithPackage("run();\n", "A", "1.0"));
        Assert.Equal("#!/usr/bin/env dotnet\n#:package A@1.0\nrun();\n", FileApp.WithPackage("#!/usr/bin/env dotnet\nrun();\n", "A", "1.0"));
    }

    [Fact]
    public void Changes_the_version_of_a_package_in_place()
        => Assert.Equal(Code.Replace("Dapper@2.1.35", "dapper@2.1.66"), FileApp.WithPackage(Code, "dapper", "2.1.66"));

    [Fact]
    public void Removes_a_package_and_nothing_else()
        => Assert.Equal(Code.Replace("#:package Dapper@2.1.35\n", ""), FileApp.WithoutPackage(Code, "DAPPER"));
}

[Collection("dotnet root")] // builds for real, so it must not see the fake runtime of the uninstall tests
public sealed class SingleFileTests : IAsyncLifetime
{
    readonly SdkService sdks = new();
    readonly ProjectService projects;
    readonly Runner runner;
    readonly List<string> created = [];
    string name = "";

    public SingleFileTests()
    {
        projects = new ProjectService(sdks, new NuGetService());
        runner = new Runner(projects, sdks, new DbService(projects));
    }

    string Dir => projects.Dir(name);
    string Source => File.ReadAllText(Path.Combine(Dir, "Program.cs"));

    public async Task InitializeAsync()
    {
        var sdk = sdks.Installed().First(s => s.Major >= 10);
        name = (await projects.CreateAsync("single-" + Guid.NewGuid().ToString("N")[..6], "single", sdk.Version, CancellationToken.None)).Name;
        created.Add(name);
    }

    public async Task DisposeAsync()
    {
        foreach (var n in created.Where(n => Directory.Exists(Path.Combine(Paths.Projects, n))))
        {
            await runner.StopWarmAsync(n);
            projects.Delete(n);
        }
    }

    async Task<List<JsonElement>> Run(string project)
    {
        var events = new List<JsonElement>();
        await foreach (var ev in runner.Start(project, new RunOptions(null, 60, false)).Events.Reader.ReadAllAsync())
            events.Add(JsonSerializer.SerializeToElement(ev));
        return events;
    }

    static string? Text(JsonElement e, string property) => e.TryGetProperty(property, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    static string Output(List<JsonElement> events) => string.Concat(events.Where(e => Text(e, "t") is "out" or "err" or "log").Select(e => Text(e, "s")));

    static void AssertRan(List<JsonElement> events, string expected)
    {
        var done = events.Single(e => Text(e, "t") == "done");
        Assert.True(done.GetProperty("ok").GetBoolean(), Output(events) + string.Join("\n", events.Where(e => Text(e, "t") == "diag")));
        Assert.Contains(expected, Output(events));
    }

    [SdkFact]
    public void A_single_file_project_is_one_Program_cs()
    {
        Assert.True(File.Exists(Path.Combine(Dir, "Program.cs")));
        Assert.False(File.Exists(Path.Combine(Dir, ProjectService.CsprojName)));
        Assert.Equal(["Program.cs", "global.json"], projects.Files(name).Select(f => f.Path).Order(StringComparer.Ordinal));
        Assert.Empty(projects.Packages(name));
    }

    [SdkFact]
    public async Task It_runs_with_the_kit_and_its_packages()
    {
        projects.SetPackage(name, "Humanizer.Core", "2.14.1");
        projects.Write(name, "Program.cs", Source + "\nSystem.Console.WriteLine(Humanizer.NumberToWordsExtension.ToWords(42, new System.Globalization.CultureInfo(\"en\")));\nSystem.Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new { ok = 1 }));\n");

        var events = await Run(name);

        AssertRan(events, "forty-two");
        Assert.Contains("{\"ok\":1}", Output(events));
    }

    [SdkFact]
    public async Task The_editor_sees_the_kit_and_the_packages_and_accepts_the_directives()
    {
        projects.SetPackage(name, "Humanizer.Core", "2.14.1");
        var code = new CodeService(projects, sdks);
        try
        {
            await code.Open(name);
            Assert.Null(code.LoadError(name));
            var text = Source + "\nPg.SqliteConnectionString.Dump();\nHumanizer.InflectorExtensions.Pascalize(\"a\").Dump();\n";

            var diagnostics = await code.DiagnosticsAsync(name, "Program.cs", text, CancellationToken.None);

            Assert.NotNull(diagnostics);
            Assert.DoesNotContain(diagnostics, d => d.Sev == "error");
        }
        finally { await code.RemoveAsync(name, () => { }); }
    }

    [SdkTheory]
    [InlineData("#:bogus thing\n", 1, "bogus")]
    [InlineData("#:package Humanizer.Core@2.14.1\n#:package Humanizer.Core@2.8.0\n", 2, "Humanizer.Core")]
    public async Task A_directive_dotnet_refuses_is_reported_on_its_line(string directives, int line, string about)
    {
        projects.Write(name, "Program.cs", directives + "Console.WriteLine(1);\n");

        var events = await Run(name);

        var diag = events.Single(e => Text(e, "t") == "diag");
        Assert.Equal(("Program.cs", "error", ""), (Text(diag, "file"), Text(diag, "sev"), Text(diag, "code")));
        Assert.Equal((line, 1), (diag.GetProperty("line").GetInt32(), diag.GetProperty("col").GetInt32()));
        Assert.Contains(about, Text(diag, "msg"));
        Assert.DoesNotContain(events, e => Text(e, "s")?.StartsWith("The build failed without") == true);
    }

    [SdkFact]
    public async Task A_compile_error_is_reported_on_Program_cs()
    {
        projects.Write(name, "Program.cs", "int x = \"a\";\n");

        var events = await Run(name);

        var diag = events.Single(e => Text(e, "t") == "diag" && Text(e, "code") == "CS0029");
        Assert.Equal("Program.cs", Text(diag, "file"));
        Assert.Equal(1, diag.GetProperty("line").GetInt32());
    }

    [SdkFact]
    public void Its_only_source_cannot_be_renamed_deleted_or_joined_by_another()
    {
        Assert.Throws<ApiException>(() => projects.DeleteFile(name, "Program.cs"));
        Assert.Throws<ApiException>(() => projects.RenameFile(name, "Program.cs", "Main.cs"));
        Assert.Throws<ApiException>(() => projects.Create(name, "Other.cs", null));
        Assert.Throws<ApiException>(() => projects.Create(name, ProjectService.CsprojName, null));
        Assert.Throws<ApiException>(() => projects.Write(name, "Directory.Build.props", "<Project />"));
        projects.Create(name, "notes.md", null); // other text files are welcome
        projects.RenameFile(name, "notes.md", "read.md");
        Assert.Throws<ApiException>(() => projects.Write(name, "Other.cs/", "x"));
        Assert.False(Directory.Exists(Path.Combine(Dir, "Other.cs")));
        Assert.Throws<ApiException>(() => projects.RenameFile(name, "read.md", "Read.cs"));
    }

    [SdkFact]
    public async Task A_renamed_and_a_duplicated_copy_still_run()
    {
        projects.Write(name, "Program.cs", "System.Console.WriteLine(\"still here\");\n");
        AssertRan(await Run(name), "still here");

        var copy = projects.Duplicate(name).Name;
        created.Add(copy);
        AssertRan(await Run(copy), "still here");

        var renamed = projects.Rename(name, name + "-renamed").Name;
        created.Add(renamed);
        AssertRan(await Run(renamed), "still here");
    }

    [SdkFact]
    public void An_export_can_be_imported_again()
    {
        var zip = Path.Combine(Path.GetTempPath(), name + ".zip");
        try
        {
            projects.Export(name, zip);
            var info = projects.Import(zip);
            created.Add(info.Name);

            Assert.Equal("single", info.Template);
            Assert.True(File.Exists(Path.Combine(projects.Dir(info.Name), "Program.cs")));
            Assert.False(File.Exists(Path.Combine(projects.Dir(info.Name), ProjectService.CsprojName)));
        }
        finally { File.Delete(zip); }
    }

    [SdkFact(SdkNeed.Net10AsDefault)]
    public void An_import_from_a_machine_with_another_sdk_takes_the_default_one()
    {
        var standard = sdks.Default()!;
        var zip = Path.Combine(Path.GetTempPath(), name + "-sdk.zip");
        try
        {
            projects.Export(name, zip);
            using (var archive = ZipFile.Open(zip, ZipArchiveMode.Update))
            {
                archive.GetEntry("playground.json")!.Delete();
                using var writer = new StreamWriter(archive.CreateEntry("playground.json").Open());
                writer.Write("""{"name":"n","template":"single","sdk":"0.0.1","tfm":"net8.0","config":"Release"}""");
            }

            var info = projects.Import(zip);
            created.Add(info.Name);

            Assert.Equal(standard.Version, info.Sdk);
            Assert.Equal($"net{standard.Major}.0", info.Tfm);
        }
        finally { File.Delete(zip); }
    }

    [SdkFact(SdkNeed.Net10AndOlder)]
    public async Task An_older_sdk_is_refused()
    {
        var old = sdks.Installed().First(s => s.Major < 10);

        var created = await Assert.ThrowsAsync<ApiException>(() => projects.CreateAsync("single-old", "single", old.Version, CancellationToken.None));
        var switched = Assert.Throws<ApiException>(() => projects.UpdateSettings(name, new(old.Version, null, null, null)));

        Assert.Equal(400, created.Status);
        Assert.Equal(400, switched.Status);
    }
}
