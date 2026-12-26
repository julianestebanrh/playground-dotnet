using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Logging.Abstractions;
using Playground.App.Core;
using Xunit;

namespace Playground.Tests;

/// <summary>The window's message loop against the host's lifetime, with a fake loop that ends when "closed".</summary>
public class DesktopShellTests
{
    static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);

    readonly ApplicationLifetime lifetime = new(NullLogger<ApplicationLifetime>.Instance);
    readonly ManualResetEventSlim closed = new();
    int closes;

    void Close()
    {
        Interlocked.Increment(ref closes);
        closed.Set();
    }

    [Fact]
    public async Task Stopping_the_host_closes_the_window()
    {
        using var ready = new ManualResetEventSlim();
        var loop = Task.Run(() => DesktopShell.RunWindow(lifetime, onReady => { onReady(); ready.Set(); closed.Wait(); }, Close));
        Assert.True(ready.Wait(Limit));

        lifetime.StopApplication();

        await loop.WaitAsync(Limit);
        Assert.Equal(1, closes);
    }

    [Fact]
    public async Task A_stop_requested_before_the_window_exists_closes_it_once_it_does()
    {
        lifetime.StopApplication();
        var closesBeforeReady = -1;

        await Task.Run(() => DesktopShell.RunWindow(lifetime, onReady =>
        {
            closesBeforeReady = closes;
            onReady();
            closed.Wait();
        }, Close)).WaitAsync(Limit);

        Assert.Equal(0, closesBeforeReady);
        Assert.Equal(1, closes);
    }

    [Fact]
    public void A_window_the_user_closed_is_not_closed_again_by_the_shutdown()
    {
        DesktopShell.RunWindow(lifetime, onReady => onReady(), Close);

        lifetime.StopApplication();

        Assert.False(closed.Wait(TimeSpan.FromMilliseconds(200)));
        Assert.Equal(0, closes);
    }
}
