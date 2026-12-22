using System.Reflection;
using Playground.App.Services;
using Xunit;

namespace Playground.Tests;

public class EntryPointTests
{
    [Fact]
    public void Entry_point_is_a_synchronous_STA_main_so_the_Windows_window_can_render()
    {
        var entry = typeof(CodeService).Assembly.EntryPoint!;

        // An async or top-level-statement entry point compiles to "<Main>" and cannot carry [STAThread];
        // WebView2 then fails to initialize and the window stays black.
        Assert.Equal("Main", entry.Name);
        Assert.Equal(typeof(void), entry.ReturnType);
        Assert.NotNull(entry.GetCustomAttribute<STAThreadAttribute>());
    }
}
