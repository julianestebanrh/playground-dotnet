using System.Diagnostics;
using Playground.App.Core;
using Xunit;

namespace Playground.Tests;

public class ProcTests
{
    [Fact]
    public async Task A_failure_while_taking_the_output_reaches_the_caller()
    {
        var psi = Proc.Info("dotnet", ["--version"], null, null);

        await Assert.ThrowsAsync<FormatException>(() => Proc.Stream(psi, (_, _) => throw new FormatException("bad line"), CancellationToken.None));
    }

    [Fact]
    public async Task A_time_limit_holds_when_a_process_left_behind_keeps_the_output_open()
    {
        if (OperatingSystem.IsWindows()) return; // needs a POSIX shell

        var watch = Stopwatch.StartNew();
        // The subshell ends at once, so its sleep is no longer in the tree that gets killed, yet it holds the output.
        var (_, output) = await Proc.Capture("/bin/sh", ["-c", "(sleep 20 &); echo started; sleep 30"], timeout: TimeSpan.FromSeconds(1));

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"returned after {watch.Elapsed.TotalSeconds:0.0}s");
        Assert.Contains("started", output);
    }
}
