using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Playground.App.Core;
using Playground.App.Services;
using Xunit;

namespace Playground.Tests;

/// <summary>Requests that reach one project at the same time must not pull its folder from under each other.</summary>
[Collection("dotnet root")] // restores for real, so it must not see the fake runtime of the uninstall tests
public sealed class ProjectChangeTests : IAsyncLifetime
{
    static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);
    static readonly TimeSpan LongEnoughToAnswer = TimeSpan.FromMilliseconds(500);

    readonly WebApplication app = Playground.App.Program.Build([], 0);
    readonly List<string> names = [];
    readonly ManualResetEventSlim reached = new();
    readonly ManualResetEventSlim carryOn = new();
    HttpClient http = null!;
    ProjectService projects = null!;
    string name = "";
    string sdk = "";

    public async Task InitializeAsync()
    {
        await app.StartAsync();
        http = new HttpClient(new SocketsHttpHandler { UseCookies = false }) { BaseAddress = new Uri(app.Urls.First()) };
        http.DefaultRequestHeaders.Add("Cookie", $"{Security.CookieName}={Security.Token}");
        projects = app.Services.GetRequiredService<ProjectService>();
        sdk = app.Services.GetRequiredService<SdkService>().Installed().First(s => s.Major >= 10).Version;
        name = (await projects.CreateAsync("chg-" + Guid.NewGuid().ToString("N")[..6], "hello", sdk, CancellationToken.None)).Name;
        names.Add(name);
    }

    public async Task DisposeAsync()
    {
        carryOn.Set();
        foreach (var n in names.Where(Exists))
        {
            await app.Services.GetRequiredService<Runner>().StopWarmAsync(n);
            projects.Delete(n);
        }
        http.Dispose();
        await app.DisposeAsync();
    }

    static bool Exists(string project) => Directory.Exists(Path.Combine(Paths.Projects, project));

    Task<HttpResponseMessage> Send(string method, string path, object? body = null) =>
        http.SendAsync(new HttpRequestMessage(new HttpMethod(method), $"/api/projects/{path}")
        {
            Content = body is null ? null : new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
        });

    /// <summary>Holds the first caller of a test hook until the test says to carry on.</summary>
    Action HoldTheFirst()
    {
        var callers = 0;
        return () =>
        {
            if (Interlocked.Increment(ref callers) != 1) return;
            reached.Set();
            carryOn.Wait(Patience);
        };
    }

    async Task Reached() => Assert.True(await Task.Run(() => reached.Wait(Patience)), "the request never got there");

    [Theory]
    [InlineData("<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup>")] // not XML
    [InlineData("<Project Sdk=\"Microsoft.NET.Sdk\" />")] // nowhere to write the name
    public async Task A_project_whose_project_file_cannot_be_read_can_still_be_renamed(string broken)
    {
        File.WriteAllText(Path.Combine(projects.Dir(name), ProjectService.CsprojName), broken);
        var renamed = name + "-moved";
        names.Add(renamed);

        var response = await Send("POST", $"{name}/rename", new { to = renamed });

        Assert.Equal(200, (int)response.StatusCode);
        Assert.Equal(broken, File.ReadAllText(Path.Combine(projects.Dir(renamed), ProjectService.CsprojName))); // left for the person to fix
    }

    [Fact]
    public async Task A_refused_rename_keeps_the_language_workspace()
    {
        var other = (await projects.CreateAsync(name + "-other", "hello", null, CancellationToken.None)).Name;
        names.Add(other);
        var code = app.Services.GetRequiredService<CodeService>();

        async Task<object?> Workspace()
        {
            const string text = "System.Cons";
            for (var i = 0; i < 60; i++)
            {
                if ((await code.CompleteAsync(name, "Program.cs", text, text.Length, null, CancellationToken.None)).Ready) return code.Workspace(name);
                await Task.Delay(500);
            }
            throw new TimeoutException("The language service never became ready.");
        }

        var before = await Workspace();
        var refused = await Send("POST", $"{name}/rename", new { to = other });

        Assert.Equal(409, (int)refused.StatusCode);
        Assert.NotNull(before);
        Assert.Same(before, await Workspace()); // neither dropped nor rebuilt
    }

    [Fact]
    public async Task A_rename_waits_for_the_completion_that_is_reading_the_project_folder()
    {
        var code = app.Services.GetRequiredService<CodeService>();
        await code.Open(name).WaitAsync(Patience); // the references are loaded: completions answer from here on
        code.BeforeSnapshot = HoldTheFirst();
        var reading = Send("POST", $"{name}/code/complete", new { path = "Program.cs", text = "System.", offset = 7 });
        await Reached();
        var queued = code.CompleteAsync(name, "Program.cs", "System.", 7, null, CancellationToken.None);
        var renamed = name + "-moved";
        names.Add(renamed);

        var rename = Send("POST", $"{name}/rename", new { to = renamed });
        await Task.Delay(LongEnoughToAnswer);
        var early = rename.IsCompleted;
        carryOn.Set();

        Assert.False(early, "the folder moved under a request that was reading it");
        Assert.Equal(200, (int)(await reading).StatusCode);
        Assert.False((await queued.WaitAsync(Patience)).Ready); // its turn came too late to be worth answering
        Assert.Equal(200, (int)(await rename).StatusCode);
    }

    [Theory]
    [InlineData("POST", "clean")]
    [InlineData("PUT", "settings")]
    [InlineData("DELETE", "packages/Humanizer.Core")]
    public async Task A_delete_waits_for_a_change_that_is_waiting_for_the_background_build(string method, string route)
    {
        projects.SetPackage(name, "Humanizer.Core", "2.14.1");
        var build = new TaskCompletionSource();
        var stopping = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = app.Services.GetRequiredService<Runner>().WarmAsync(name, stop =>
        {
            stop.Register(stopping.SetResult);
            return build.Task; // ends only when told to, stopped or not
        });
        var change = Send(method, $"{name}/{route}", route == "settings" ? new { sdk } : null);
        // Only a change stops the build, once the project is its own: a delete sent before that could get there first.
        await stopping.Task.WaitAsync(Patience);

        var delete = Send("DELETE", name);
        await Task.Delay(LongEnoughToAnswer);
        var early = delete.IsCompleted;
        build.SetResult();

        Assert.False(early, "the delete did not wait for the change");
        Assert.True((await change).IsSuccessStatusCode, await (await change).Content.ReadAsStringAsync());
        Assert.Equal(204, (int)(await delete).StatusCode);
        Assert.False(Exists(name));
    }

    [Fact]
    public async Task While_a_package_is_installed_settings_are_saved_at_once_and_a_delete_waits()
    {
        projects.BeforeRestore = HoldTheFirst();
        var add = Send("POST", $"{name}/packages", new { id = "Humanizer.Core", version = "2.14.1" });
        await Reached();

        // Run builds with the configuration on disk: choosing one must not queue behind a restore.
        using var settings = await Send("PUT", $"{name}/settings", new { config = "Debug" }).WaitAsync(Patience);
        var delete = Send("DELETE", name);
        await Task.Delay(LongEnoughToAnswer);
        var early = delete.IsCompleted;
        carryOn.Set();

        Assert.Equal(200, (int)settings.StatusCode);
        Assert.False(early, "the delete did not wait for the restore");
        Assert.Equal(200, (int)(await add).StatusCode);
        Assert.Equal(204, (int)(await delete).StatusCode);
        Assert.False(Exists(name));
    }

    [Theory]
    [InlineData("DELETE")]
    [InlineData("POST")]
    public async Task A_delete_or_rename_waits_for_the_settings_being_saved(string method)
    {
        projects.BeforeSave = HoldTheFirst();
        var save = Send("PUT", $"{name}/settings", new { args = "one two" });
        await Reached();
        var renamed = name + "-moved";
        names.Add(renamed);

        var change = method == "DELETE" ? Send("DELETE", name) : Send("POST", $"{name}/rename", new { to = renamed });
        await Task.Delay(LongEnoughToAnswer);
        var early = change.IsCompleted;
        carryOn.Set();

        Assert.False(early, "the folder went while its settings were being saved");
        Assert.Equal(200, (int)(await save).StatusCode);
        Assert.True((await change).IsSuccessStatusCode);
        Assert.False(Exists(name));
    }

    [Fact]
    public async Task Two_settings_saved_at_once_are_both_kept()
    {
        projects.BeforeSave = HoldTheFirst();
        var first = Send("PUT", $"{name}/settings", new { config = "Debug" });
        await Reached();

        var second = Send("PUT", $"{name}/settings", new { args = "one two" });
        await Task.WhenAny(second, Task.Delay(LongEnoughToAnswer));
        carryOn.Set();

        Assert.Equal(200, (int)(await first).StatusCode);
        Assert.Equal(200, (int)(await second).StatusCode);
        var info = projects.Get(name);
        Assert.Equal(("Debug", "one two"), (info.Config, info.Args));
    }

    [Fact]
    public async Task A_database_linked_while_the_databases_are_being_saved_is_added_to_them()
    {
        projects.BeforeSave = HoldTheFirst();
        var save = Send("PUT", $"{name}/settings", new { connections = new[] { "chosen" } });
        await Reached();

        var link = Task.Run(() => projects.LinkDatabase(name, "created")); // a container that has just started
        await Task.WhenAny(link, Task.Delay(LongEnoughToAnswer));
        carryOn.Set();

        Assert.Equal(200, (int)(await save).StatusCode);
        await link.WaitAsync(Patience);
        Assert.Equal(["chosen", "created"], projects.Get(name).Connections);
    }

    [Fact]
    public async Task A_change_held_up_in_one_project_does_not_hold_up_another()
    {
        var other = (await projects.CreateAsync("chg-" + Guid.NewGuid().ToString("N")[..6], "hello", sdk, CancellationToken.None)).Name;
        names.Add(other);
        projects.BeforeSave = HoldTheFirst(); // stands for a long copy or export
        var held = Send("PUT", $"{name}/settings", new { args = "one" });
        await Reached();

        var free = Send("PUT", $"{other}/settings", new { args = "two" });
        var answered = await Task.WhenAny(free, Task.Delay(TimeSpan.FromSeconds(10))) == free;
        carryOn.Set();

        Assert.True(answered, "a change in another project waited");
        Assert.Equal(200, (int)(await free).StatusCode);
        Assert.Equal(200, (int)(await held).StatusCode);
    }

    [Fact]
    public async Task A_project_duplicated_or_exported_while_its_settings_are_saved_gets_them_whole()
    {
        var copy = name + "-copy";
        names.Add(copy);
        var done = false;
        var saving = Task.Run(() =>
        {
            for (var i = 0; !Volatile.Read(ref done); i++) projects.UpdateSettings(name, new(null, null, null, $"run {i}"));
        });
        var zip = Path.Combine(Path.GetTempPath(), name + ".zip");
        try
        {
            for (var i = 0; i < 200; i++)
            {
                Assert.Equal(copy, projects.Duplicate(name).Name);
                projects.Delete(copy);
                projects.Export(name, zip);
                using var archive = ZipFile.OpenRead(zip);
                using var meta = archive.GetEntry("playground.json")!.Open();
                using var parsed = JsonDocument.Parse(meta);
            }
        }
        finally
        {
            Volatile.Write(ref done, true);
            File.Delete(zip);
        }
        await saving.WaitAsync(Patience);
    }

    [Fact]
    public async Task A_project_can_be_read_while_its_settings_are_saved()
    {
        var done = false;
        var saving = Task.Run(() =>
        {
            for (var i = 0; i < 2000; i++) projects.UpdateSettings(name, new(null, null, null, $"run {i}"));
            Volatile.Write(ref done, true);
        });
        var reading = Enumerable.Range(0, 3).Select(_ => Task.Run(() =>
        {
            while (!Volatile.Read(ref done))
            {
                Assert.Equal("hello", projects.Get(name).Template);
                Assert.Contains(projects.List(), p => p.Name == name);
            }
        })).ToList();

        await Task.WhenAll([saving, .. reading]).WaitAsync(Patience);
    }
}
