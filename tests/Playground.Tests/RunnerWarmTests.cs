using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Playground.App.Core;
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
        if (Directory.Exists(Path.Combine(Paths.Projects, name))) projects.Delete(name); // a test may have done it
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
    public async Task A_warm_up_asked_for_while_the_project_changes_does_not_start()
    {
        var restored = false;

        await runner.ChangeAsync(name, async () =>
        {
            await runner.WarmAsync(name, _ => { restored = true; return Task.CompletedTask; });
        });

        Assert.False(restored);
        Assert.False(File.Exists(Hash));

        await runner.WarmAsync(name); // once the change is over it builds as always
        Assert.True(File.Exists(Hash));
    }

    // The app can be killed by the OS as soon as StopAll returns (closing the window on macOS), so nothing may be left.
    [Fact]
    public async Task Stopping_everything_returns_once_the_running_program_has_ended()
    {
        File.WriteAllText(Path.Combine(projects.Dir(name), "Program.cs"),
            "System.Console.WriteLine(\"pid \" + System.Environment.ProcessId);\nSystem.Threading.Thread.Sleep(-1);\n");
        var session = runner.Start(name, new RunOptions(null, 60, false));
        var pid = 0;
        while (pid == 0)
        {
            var ev = JsonSerializer.SerializeToElement(await session.Events.Reader.ReadAsync());
            if (Text(ev, "t") == "out" && Text(ev, "s")!.StartsWith("pid ")) pid = int.Parse(Text(ev, "s")![4..].Trim());
        }

        runner.StopAll();

        Assert.True(session.Work!.IsCompleted);
        Assert.Throws<ArgumentException>(() => Process.GetProcessById(pid));
    }

    [Fact]
    public void Stopping_everything_returns_once_a_background_build_has_ended()
    {
        var warm = runner.WarmAsync(name);

        runner.StopAll();

        Assert.True(warm.IsCompleted);
    }

    [Fact]
    public async Task Two_deletes_at_once_delete_the_project_once()
    {
        var held = new TaskCompletionSource();
        var first = runner.ChangeAsync(name, async () => { projects.Dir(name); await held.Task; projects.Delete(name); });
        var second = runner.ChangeAsync(name, () => { projects.Delete(name); return Task.CompletedTask; });
        var early = second.IsCompleted;
        held.SetResult();

        var refused = await Record.ExceptionAsync(() => Task.WhenAll(first, second));

        Assert.False(early, "the second delete did not wait for the first");
        Assert.Equal(404, Assert.IsType<ApiException>(refused).Status);
        Assert.False(Directory.Exists(Path.Combine(Paths.Projects, name)));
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
        var warming = runner.WarmAsync(name, _ => restore.Task);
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

    /// <summary>Makes the project's reference load stall, as a restore over a dead network would.</summary>
    /// <returns>The file that appears once it is stalling.</returns>
    string Stall()
    {
        File.WriteAllText(Path.Combine(projects.Dir(name), "Directory.Build.targets"), """
            <Project>
              <Target Name="Stall" BeforeTargets="ResolveAssemblyReferences">
                <!-- The command reports itself and becomes the sleep, so a stop has nothing left to miss. -->
                <Exec Command="echo $$ > stalled.tmp; mv stalled.tmp stalled; exec sleep 60" Condition="'$(OS)' != 'Windows_NT'" />
                <Exec Command="type nul > stalled &amp;&amp; ping -n 61 127.0.0.1 > nul" Condition="'$(OS)' == 'Windows_NT'" />
              </Target>
            </Project>
            """);
        return Path.Combine(projects.Dir(name), "stalled");
    }

    static async Task Appears(string file)
    {
        for (var i = 0; !File.Exists(file); i++)
        {
            Assert.True(i < 600, "the load never got as far as stalling");
            await Task.Delay(100);
        }
    }

    [Fact]
    public async Task Stopping_a_warm_up_ends_the_reference_load_it_waits_for()
    {
        var code = new CodeService(projects, sdks);
        var stalled = Stall();
        var load = Task.CompletedTask;
        var warming = runner.WarmAsync(name, ct => load = code.Open(name, ct)); // as code/open wires them
        await Appears(stalled);

        await runner.StopWarmAsync(name).WaitAsync(TimeSpan.FromSeconds(20));

        Assert.True(load.IsCompleted, "the load, and its dotnet processes, outlived the stop");
        Assert.True(warming.IsCompleted);
    }

    [Fact]
    public async Task A_stopped_load_is_not_a_failed_one()
    {
        var code = new CodeService(projects, sdks);
        var stalled = Stall();
        using var stop = new CancellationTokenSource();
        var load = code.Open(name, stop.Token);
        await Appears(stalled);

        stop.Cancel();
        await load.WaitAsync(TimeSpan.FromSeconds(20));

        // The very next request loads again, without the pause that follows a failure.
        File.Delete(Path.Combine(projects.Dir(name), "Directory.Build.targets"));
        var ready = false;
        for (var i = 0; i < 40 && !ready; i++)
        {
            ready = (await code.CompleteAsync(name, "Program.cs", "System.", 7, null, CancellationToken.None)).Ready;
            if (!ready) await Task.Delay(250);
        }
        Assert.True(ready);
    }

    /// <summary>Holds back what a task started under it does next, until the test lets it carry on.</summary>
    sealed class Held : SynchronizationContext
    {
        readonly ConcurrentQueue<(SendOrPostCallback Work, object? State)> queue = new();

        public override void Post(SendOrPostCallback d, object? state) => queue.Enqueue((d, state));

        public T Start<T>(Func<T> start)
        {
            var previous = Current;
            SetSynchronizationContext(this);
            try { return start(); }
            finally { SetSynchronizationContext(previous); }
        }

        public async Task<bool> RunUntil(Func<bool> done, TimeSpan limit)
        {
            for (var watch = System.Diagnostics.Stopwatch.StartNew(); !done(); await Task.Delay(20))
            {
                if (watch.Elapsed > limit) return false;
                Start(() => { while (queue.TryDequeue(out var next)) next.Work(next.State); return true; });
            }
            return true;
        }
    }

    [Fact]
    public async Task Stopping_a_load_does_not_wait_for_one_started_afterwards()
    {
        var code = new CodeService(projects, sdks);
        var stalled = Stall();
        var held = new Held(); // so the stopped load cannot end before the newer one has started
        using var stop = new CancellationTokenSource();
        var load = held.Start(() => code.Open(name, stop.Token));
        Assert.True(await held.RunUntil(() => File.Exists(stalled), TimeSpan.FromSeconds(60)));

        stop.Cancel();
        using var stopNewer = new CancellationTokenSource();
        var newer = code.Open(name, stopNewer.Token); // as a completion request does
        try
        {
            Assert.True(await held.RunUntil(() => load.IsCompleted, TimeSpan.FromSeconds(20)), "the stop waited for a load started after it");
            Assert.False(newer.IsCompleted); // which it left running
        }
        finally
        {
            stopNewer.Cancel();
            await newer.WaitAsync(TimeSpan.FromSeconds(20));
        }
    }

    [Fact]
    public async Task The_request_after_a_first_load_starts_no_other()
    {
        var code = new CodeService(projects, sdks);
        await code.Open(name); // restores: the project never was
        Assert.Null(code.LoadError(name));

        var again = code.Open(name);

        Assert.True(again.IsCompleted, "the request after the first load started another one");
        await again;
    }

    /// <summary>
    /// Holds the restore open after it has written the assets file, and counts how often references are resolved
    /// (once by every load that gets that far).
    /// </summary>
    /// <returns>The file that appears once the restore is being held.</returns>
    string HoldRestore(int seconds)
    {
        File.WriteAllText(Path.Combine(projects.Dir(name), "Directory.Build.targets"), $$"""
            <Project>
              <Target Name="Hold" AfterTargets="Restore">
                <Exec Command="echo x > restored; exec sleep {{seconds}}" Condition="'$(OS)' != 'Windows_NT'" />
                <Exec Command="type nul > restored &amp;&amp; ping -n {{seconds + 1}} 127.0.0.1 > nul" Condition="'$(OS)' == 'Windows_NT'" />
              </Target>
              <Target Name="Count" BeforeTargets="ResolveAssemblyReferences">
                <WriteLinesToFile File="resolutions" Lines="x" />
              </Target>
            </Project>
            """);
        return Path.Combine(projects.Dir(name), "restored");
    }

    int Resolutions() => File.ReadAllLines(Path.Combine(projects.Dir(name), "resolutions")).Length;

    [Fact]
    public async Task A_request_made_while_a_load_restores_joins_it()
    {
        var code = new CodeService(projects, sdks);
        var restored = HoldRestore(seconds: 5);
        var first = code.Open(name);
        await Appears(restored);

        var during = code.Open(name);
        await Task.WhenAll(first, during).WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Null(code.LoadError(name));
        Assert.Equal(1, Resolutions());
    }

    [Fact]
    public async Task A_request_after_a_stopped_restore_loads_again()
    {
        var code = new CodeService(projects, sdks);
        var restored = HoldRestore(seconds: 60);
        using var stop = new CancellationTokenSource();
        var load = code.Open(name, stop.Token);
        await Appears(restored);

        stop.Cancel();
        await code.Open(name).WaitAsync(TimeSpan.FromSeconds(60)); // not the stopped one
        await load.WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Null(code.LoadError(name));
        Assert.Equal(1, Resolutions());
    }

    [Fact]
    public async Task A_load_that_fails_after_its_restore_is_retried_by_the_next_request()
    {
        var code = new CodeService(projects, sdks);
        await code.Open(name); // so there are references from before
        Assert.Null(code.LoadError(name));

        var dir = projects.Dir(name);
        File.WriteAllText(Path.Combine(dir, "Directory.Build.targets"), """
            <Project>
              <Target Name="Break" BeforeTargets="ResolveAssemblyReferences">
                <Error Condition="Exists('broken')" Text="broken" />
              </Target>
            </Project>
            """);
        File.WriteAllText(Path.Combine(dir, "broken"), "");
        File.Delete(Path.Combine(dir, "obj", "project.assets.json")); // so the next load restores
        await code.Open(name);
        Assert.Equal("could not resolve references", code.LoadError(name));

        File.Delete(Path.Combine(dir, "broken"));
        await code.Open(name);

        Assert.Null(code.LoadError(name));
    }

    static async Task<bool> Ends(int pid)
    {
        for (var i = 0; i < 50; i++, await Task.Delay(100))
        {
            try { using var process = Process.GetProcessById(pid); }
            catch (ArgumentException) { return true; }
        }
        return false;
    }

    [Fact]
    public async Task Deleting_a_project_ends_the_load_a_completion_request_started()
    {
        if (OperatingSystem.IsWindows()) return; // the stall does not say which process it is there
        var code = new CodeService(projects, sdks);
        var stalled = Stall();
        var asking = code.CompleteAsync(name, "Program.cs", "System.", 7, null, CancellationToken.None);
        await Appears(stalled);
        var pid = int.Parse(File.ReadAllText(stalled));

        Task<CompletionResult>? during = null;
        await code.RemoveAsync(name, () =>
        {
            // Asked while the folder goes: answered at once, without loading again.
            during = code.CompleteAsync(name, "Program.cs", "System.", 7, null, CancellationToken.None);
            Assert.True(during.IsCompleted, "a load was started while the project was being deleted");
            projects.Delete(name);
        }).WaitAsync(TimeSpan.FromSeconds(20));

        Assert.True(await Ends(pid), "the load outlived the project");
        Assert.False((await during!).Ready);
        await asking;
    }

    [Fact]
    public async Task A_load_that_never_finishes_is_given_up_after_its_time_limit()
    {
        var code = new CodeService(projects, sdks) { LoadTimeout = TimeSpan.FromSeconds(8) };
        Stall();

        await code.Open(name).WaitAsync(TimeSpan.FromSeconds(30)); // the stall alone lasts a minute

        Assert.Equal("loading the references timed out", code.LoadError(name));
    }
}
