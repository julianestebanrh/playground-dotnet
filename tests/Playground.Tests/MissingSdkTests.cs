using System.Diagnostics;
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
    readonly string fake = Directory.CreateTempSubdirectory("pg-dotnet-").FullName;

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
        Directory.Delete(fake, true);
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

    const string HandEdited = $"This project's global.json asks for SDK {Missing}, which is not installed. Fix that file, or install the SDK from the SDKs panel.";

    // global.json edited by hand: the toolbar's SDK is installed, the one the file asks for is not.
    [SdkTheory]
    [InlineData(FileApp.TemplateId)]
    [InlineData("hello")]
    public async Task A_global_json_asking_for_a_missing_SDK_is_refused_whatever_the_toolbar_says(string template)
    {
        var sdk = Newer();
        var name = await Create(template, sdk);
        Pin(name, "global.json", sdk.Version);
        var before = Contents(name);

        var events = await Run(name);
        var error = await Assert.ThrowsAsync<ApiException>(() => projects.AddPackageAsync(name, "Humanizer.Core", "2.14.1", CancellationToken.None));
        var code = new CodeService(projects, sdks);
        await code.Open(name);

        Assert.Equal(HandEdited + "\n", Output(events));
        Assert.Equal((409, HandEdited), (error.Status, error.Message));
        Assert.Equal(HandEdited, code.LoadError(name));
        Assert.Equal(before, Contents(name));
    }

    // Asking for another version is not asking for a missing one: nothing changes for a global.json dotnet accepts.
    [SdkFact]
    public async Task A_global_json_edited_to_accept_another_SDK_still_runs()
    {
        var sdk = Newer();
        var name = await Create("hello", sdk);
        File.WriteAllText(Path.Combine(projects.Dir(name), "global.json"), """
            {
              // by hand
              "sdk": { "version": "8.0.100", "rollForward": "latestMajor" },
            }
            """);

        var events = await Run(name);

        Assert.True(events[^1].GetProperty("ok").GetBoolean(), Output(events));
        Assert.Equal(sdk.Version, Text(events.Single(e => Text(e, "t") == "start"), "sdk"));
    }

    // A version held by two dotnet folders is listed under the first only: what matters is that the named one accepts.
    [SdkFact(SdkNeed.Net10AndShell)]
    public async Task A_global_json_the_named_dotnet_accepts_keeps_working_when_another_folder_lists_that_version()
    {
        if (OperatingSystem.IsWindows()) return; // the attribute already skips it; this is for the platform analyzer
        string Folder(string name, params string[] versions)
        {
            var root = Path.Combine(fake, name);
            foreach (var version in versions) Directory.CreateDirectory(Path.Combine(root, "sdk", version));
            File.WriteAllText(Path.Combine(root, "dotnet"), "#!/bin/sh\necho 10.0.997\n");
            File.SetUnixFileMode(Path.Combine(root, "dotnet"), UnixFileMode.UserRead | UnixFileMode.UserExecute);
            return root;
        }
        var two = new SdkService([Folder("first", "10.0.997"), Folder("second", "10.0.997", "10.0.998")]);
        File.WriteAllText(Path.Combine(fake, "global.json"), """{"sdk":{"version":"10.0.997"}}""");

        Assert.Equal("10.0.998", (await two.ForProjectAsync("10.0.998", fake))?.Version);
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
    public async Task Looks_for_an_SDK_that_fits_in_every_dotnet_folder()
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

            var found = await new SdkService([broken, real.Root]).ForProjectAsync(Missing, dir);

            Assert.Equal((real.Version, real.Dotnet), (found?.Version, found?.Dotnet));
        }
        finally { Directory.Delete(dir, true); }
    }

    // A dotnet folder holding SDK 10.0.998, whose "dotnet" is this shell line; every call is logged.
    SdkService StandIn(string body, TimeSpan refusal = default)
    {
        Directory.CreateDirectory(Path.Combine(fake, "sdk", "10.0.998"));
        var exe = Path.Combine(fake, "dotnet");
        File.WriteAllText(exe, $"#!/bin/sh\necho \"$@\" >> '{fake}/calls'\n{body}\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(exe, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        return new SdkService([fake]) { RefusalTime = refusal };
    }

    string[] Calls => File.Exists(Path.Combine(fake, "calls")) ? File.ReadAllLines(Path.Combine(fake, "calls")) : [];

    async Task Asked()
    {
        while (Calls.Length == 0) await Task.Delay(20);
    }

    // The refusal is not kept for ever: the SDK may have been half installed when dotnet was asked.
    [SdkFact(SdkNeed.Net10AndShell)]
    public async Task An_SDK_that_finishes_installing_is_noticed()
    {
        var name = await CreateWithoutItsSdk("hello");
        var standIn = StandIn($"[ -f '{fake}/sdk/10.0.998/dotnet.dll' ] && echo 10.0.998 || exit 1");
        Assert.Null(await standIn.ForProjectAsync(Missing, projects.Dir(name)));

        File.WriteAllText(Path.Combine(fake, "sdk", "10.0.998", "dotnet.dll"), "");

        Assert.Equal("10.0.998", (await standIn.ForProjectAsync(Missing, projects.Dir(name)))?.Version);
    }

    // The editor asks on every request: dotnet is not run for each one.
    [SdkFact(SdkNeed.Net10AndShell)]
    public async Task A_refusal_is_not_asked_again_at_once()
    {
        var name = await CreateWithoutItsSdk("hello");
        var standIn = StandIn("exit 1", TimeSpan.FromMinutes(1));

        await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => standIn.ForProjectAsync(Missing, projects.Dir(name))));
        await standIn.ForProjectAsync(Missing, projects.Dir(name));

        Assert.Equal(["--version"], Calls);
    }

    [SdkFact(SdkNeed.Net10AndShell)]
    public async Task A_slow_dotnet_does_not_hold_up_other_projects()
    {
        var name = await CreateWithoutItsSdk("hello");
        var standIn = StandIn("sleep 4; exit 1");
        var service = new ProjectService(standIn, new NuGetService());
        var slow = new Runner(service, standIn, new DbService(service));
        var code = new CodeService(service, standIn);
        var warm = Task.Run(() => slow.WarmAsync(name, ct => code.Open(name, ct)));
        await Asked();

        var waited = Stopwatch.StartNew();
        await Task.Run(() => slow.ChangeAsync("another-project", () => Task.CompletedTask));
        var elapsed = waited.Elapsed;
        await warm;

        Assert.True(elapsed < TimeSpan.FromSeconds(2), $"waited {elapsed}");
    }

    [SdkFact(SdkNeed.Net10AndShell)]
    public async Task Removing_a_project_while_dotnet_is_asked_waits_for_it()
    {
        var name = await CreateWithoutItsSdk("hello");
        var standIn = StandIn($"sleep 2; echo done >> '{fake}/calls'; exit 1");
        var service = new ProjectService(standIn, new NuGetService());
        var code = new CodeService(service, standIn);
        var load = Task.Run(() => code.Open(name));
        await Asked();

        await Task.Run(() => code.RemoveAsync(name, () =>
        {
            Assert.Contains("done", Calls); // a process in the folder would block its removal on Windows
            service.Delete(name);
        })).WaitAsync(TimeSpan.FromSeconds(30));
        await load.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.False(Directory.Exists(Path.Combine(Paths.Projects, name)));
        created.Remove(name);
    }

    // A load stopped while dotnet was still being asked must not go on to restore.
    [SdkFact(SdkNeed.Net10AndShell)]
    public async Task A_load_stopped_while_dotnet_is_asked_does_not_restore()
    {
        var name = await CreateWithoutItsSdk("hello");
        var standIn = StandIn("sleep 2; echo 10.0.998");
        var code = new CodeService(new ProjectService(standIn, new NuGetService()), standIn);
        using var stop = new CancellationTokenSource();
        var load = Task.Run(() => code.Open(name, stop.Token));
        await Asked();

        stop.Cancel();
        await load.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(["--version"], Calls);
    }

    [SdkFact]
    public async Task A_project_that_names_no_SDK_is_refused_in_plain_words()
    {
        var name = await CreateWithoutItsSdk("hello");
        var meta = Path.Combine(projects.Dir(name), "playground.json");
        File.WriteAllText(meta, File.ReadAllText(meta).Replace($"\"{Missing}\"", "null"));

        var events = await Run(name);

        Assert.Equal("The SDK this project's global.json asks for is not installed. Pick an installed one in the toolbar, or install one from the SDKs panel.\n", Output(events));
    }
}
