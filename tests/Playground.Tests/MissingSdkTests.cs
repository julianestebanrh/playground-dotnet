using System.Text.Json;
using Playground.App.Core;
using Playground.App.Services;
using Xunit;

namespace Playground.Tests;

/// <summary>A project pinned to an SDK that is not installed, which its global.json still asks dotnet for.</summary>
[Collection("dotnet root")] // builds for real, so it must not see the fake runtime of the uninstall tests
public sealed class MissingSdkTests : IAsyncLifetime
{
    const string Missing = "10.0.999";
    const string Refusal = $"SDK {Missing} is not installed. Pick an installed one in the toolbar, or install one from the SDKs panel.";

    readonly SdkService sdks = new();
    readonly ProjectService projects;
    readonly Runner runner;
    readonly List<string> created = [];

    public MissingSdkTests()
    {
        projects = new ProjectService(sdks, new NuGetService());
        runner = new Runner(projects, sdks, new DbService(projects));
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var name in created)
        {
            await runner.StopWarmAsync(name);
            projects.Delete(name);
        }
    }

    async Task<string> Create(string template, SdkInfo sdk)
    {
        var name = (await projects.CreateAsync("missing-" + Guid.NewGuid().ToString("N")[..6], template, sdk.Version, CancellationToken.None)).Name;
        created.Add(name);
        return name;
    }

    SdkInfo Newer() => sdks.Installed().First(s => s.Major >= FileApp.MinSdk);

    void Pin(string name, string file, string from) =>
        File.WriteAllText(Path.Combine(projects.Dir(name), file), File.ReadAllText(Path.Combine(projects.Dir(name), file)).Replace(from, Missing));

    /// <summary>What a project looks like on a machine that lacks its SDK: both files name it.</summary>
    async Task<string> CreateWithoutItsSdk(string template)
    {
        var sdk = Newer();
        var name = await Create(template, sdk);
        Pin(name, "global.json", sdk.Version);
        Pin(name, "playground.json", sdk.Version);
        return name;
    }

    Dictionary<string, string> Contents(string name) =>
        projects.Files(name).Select(f => f.Path).Append("playground.json").ToDictionary(p => p, p => File.ReadAllText(Path.Combine(projects.Dir(name), p)));

    async Task<List<JsonElement>> Run(string name)
    {
        var events = new List<JsonElement>();
        await foreach (var ev in runner.Start(name, new RunOptions(null, 60, false)).Events.Reader.ReadAllAsync())
            events.Add(JsonSerializer.SerializeToElement(ev));
        return events;
    }

    static string? Text(JsonElement e, string property) => e.TryGetProperty(property, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    static string Output(List<JsonElement> events) => string.Concat(events.Where(e => Text(e, "t") is "out" or "err" or "log").Select(e => Text(e, "s")));

    async Task AssertRunRefuses(string template)
    {
        var name = await CreateWithoutItsSdk(template);
        var before = Contents(name);

        var events = await Run(name);

        Assert.Equal(Refusal + "\n", Output(events));
        Assert.Equal(["err", "done"], events.Select(e => Text(e, "t")));
        Assert.False(events[^1].GetProperty("ok").GetBoolean());
        Assert.Equal(before, Contents(name));
    }

    [SdkFact]
    public Task Run_refuses_a_single_file_project() => AssertRunRefuses(FileApp.TemplateId);

    [SdkFact]
    public Task Run_refuses_a_project_with_a_project_file() => AssertRunRefuses("hello");

    [SdkFact]
    public async Task Adding_a_package_is_refused_before_anything_is_written()
    {
        var name = await CreateWithoutItsSdk("hello");
        var before = Contents(name);
        var restores = 0;
        projects.BeforeRestore = () => restores++;

        var error = await Assert.ThrowsAsync<ApiException>(() => projects.AddPackageAsync(name, "Humanizer.Core", "2.14.1", CancellationToken.None));

        Assert.Equal((409, Refusal), (error.Status, error.Message));
        Assert.Equal(0, restores);
        Assert.Equal(before, Contents(name));
    }

    [SdkFact]
    public async Task The_editor_says_why_it_has_no_references()
    {
        var name = await CreateWithoutItsSdk(FileApp.TemplateId);
        var code = new CodeService(projects, sdks);

        await code.Open(name);

        Assert.Equal(Refusal, code.LoadError(name));
    }

    // global.json accepts an installed SDK here, so dotnet builds with it: the run must go on and name that one.
    [SdkFact]
    public async Task Runs_with_the_installed_SDK_global_json_accepts_and_names_it()
    {
        var older = sdks.Installed().Last(s => s.Major >= FileApp.MinSdk);
        var name = await Create("hello", older);
        Pin(name, "playground.json", older.Version);

        var events = await Run(name);

        Assert.True(events[^1].GetProperty("ok").GetBoolean(), Output(events));
        Assert.StartsWith($"SDK {Missing} is not installed; using {older.Version} instead.", Output(events));
        Assert.Equal(older.Version, Text(events.Single(e => Text(e, "t") == "start"), "sdk"));
    }

    // The pin may be satisfied by the dotnet of another folder than the preferred SDK's: it is asked too.
    [SdkFact]
    public void Looks_for_an_SDK_that_fits_in_every_dotnet_folder()
    {
        var real = Newer();
        var dir = Directory.CreateTempSubdirectory("pg-sdk-").FullName;
        try
        {
            var broken = Path.Combine(dir, "dotnet");
            Directory.CreateDirectory(Path.Combine(broken, "sdk", "10.0.998")); // preferred: the newest of its kind
            File.WriteAllText(Path.Combine(broken, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"), "");
            File.WriteAllText(Path.Combine(dir, "global.json"), $$"""
                { "sdk": { "version": "{{real.Version}}", "rollForward": "disable" } }
                """);

            var found = new SdkService([broken, real.Root]).ForProject(Missing, dir);

            Assert.Equal((real.Version, real.Dotnet), (found?.Version, found?.Dotnet));
        }
        finally { Directory.Delete(dir, true); }
    }
}
