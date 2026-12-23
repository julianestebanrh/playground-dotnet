using System.Text.Json;
using Playground.App.Services;
using Xunit;

namespace Playground.Tests;

/// <summary>Opening a project builds it in the background, so the first Run does not pay for the build.</summary>
[Collection("dotnet root")] // builds for real, so it must not see the fake runtime of the uninstall tests
public sealed class RunnerWarmTests : IAsyncLifetime
{
    readonly SdkService sdks = new();
    readonly ProjectService projects;
    readonly Runner runner;
    string name = "";

    public RunnerWarmTests()
    {
        projects = new ProjectService(sdks, new NuGetService());
        runner = new Runner(projects, sdks, new DbService(projects));
    }

    public async Task InitializeAsync()
    {
        name = (await projects.CreateAsync("warm-" + Guid.NewGuid().ToString("N")[..6], "hello", null, CancellationToken.None)).Name;
        // CS0219: a warning the person must still see on their first Run.
        File.WriteAllText(Path.Combine(projects.Dir(name), "Program.cs"), "int unused = 1;\nSystem.Console.WriteLine(\"ran\");\n");
    }

    public async Task DisposeAsync()
    {
        await runner.StopWarmAsync(name);
        projects.Delete(name);
    }

    string Hash => Path.Combine(projects.Dir(name), ".pg", "build.hash");

    async Task<List<JsonElement>> Run(bool rebuild = false)
    {
        var events = new List<JsonElement>();
        await foreach (var ev in runner.Start(name, new RunOptions(null, 60, rebuild)).Events.Reader.ReadAllAsync())
            events.Add(JsonSerializer.SerializeToElement(ev));
        return events;
    }

    static string? Text(JsonElement e, string property) => e.TryGetProperty(property, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    static void AssertRanFromTheWarmBuild(List<JsonElement> events)
    {
        var done = events.Single(e => Text(e, "t") == "done");
        Assert.True(done.GetProperty("ok").GetBoolean());
        Assert.True(done.GetProperty("cached").GetBoolean());
        Assert.Contains(events, e => Text(e, "t") == "out" && Text(e, "s")!.Contains("ran"));
        Assert.Single(events, e => Text(e, "t") == "diag" && Text(e, "code") == "CS0219");
    }

    [Fact]
    public async Task The_first_run_after_a_warm_build_is_cached_and_keeps_the_warnings()
    {
        await runner.WarmAsync(name);
        Assert.True(File.Exists(Hash));

        AssertRanFromTheWarmBuild(await Run());

        // As before: a later cached run does not repeat them.
        Assert.DoesNotContain(await Run(), e => Text(e, "t") == "diag");
    }

    [Fact]
    public async Task A_run_clicked_while_warming_waits_for_it_instead_of_building_twice()
    {
        var warming = runner.WarmAsync(name);
        var events = await Run();
        await warming;

        AssertRanFromTheWarmBuild(events);
    }

    [Fact]
    public async Task A_run_waits_for_the_restore_the_warm_build_is_waiting_on()
    {
        var restore = new TaskCompletionSource();
        var warming = runner.WarmAsync(name, restore.Task);
        await Task.Delay(100);
        var run = Run();

        await Task.Delay(1500);
        Assert.False(run.IsCompleted);

        restore.SetResult();
        var events = await run;
        AssertRanFromTheWarmBuild(events);
        await warming;

        // Said once, so a long first restore does not look like a hung Run; a Run that did not wait says nothing.
        Assert.Single(events, Waiting);
        Assert.DoesNotContain(await Run(), Waiting);
    }

    static bool Waiting(JsonElement e) => Text(e, "t") == "log" && Text(e, "s")!.StartsWith("Waiting for the background build");

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_run_that_builds_again_after_the_warm_build_still_shows_the_warnings(bool rebuild)
    {
        await runner.WarmAsync(name);
        if (!rebuild) File.WriteAllText(Path.Combine(projects.Dir(name), "notes.md"), "changed");

        Assert.Single(await Run(rebuild), e => Text(e, "t") == "diag" && Text(e, "code") == "CS0219");
    }

    [Fact]
    public async Task An_edit_saved_while_the_warm_build_compiled_is_what_runs_next()
    {
        await runner.WarmAsync(name);
        // Saved after the compiler read the old text but before it wrote the assembly: the source looks older than the output.
        var program = Path.Combine(projects.Dir(name), "Program.cs");
        File.WriteAllText(program, "System.Console.WriteLine(\"edited\");\n");
        File.SetLastWriteTimeUtc(program, DateTime.UtcNow.AddMinutes(-5));

        Assert.Contains(await Run(), e => Text(e, "t") == "out" && Text(e, "s")!.Contains("edited"));
    }

    [Fact]
    public async Task Stopping_a_warm_build_leaves_no_cache_behind()
    {
        var warming = runner.WarmAsync(name);
        await runner.StopWarmAsync(name);

        Assert.True(warming.IsCompleted);
        Assert.False(File.Exists(Hash));
    }
}
