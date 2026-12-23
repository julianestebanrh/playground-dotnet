using System.Text.Json;
using Playground.App.Core;
using Playground.App.Services;
using Xunit;

namespace Playground.Tests;

/// <summary>The pinned benchmark baseline lives in the project folder, so it survives app restarts and new ports.</summary>
public class BaselineTests
{
    [Fact]
    public void Pinned_baseline_round_trips_and_can_be_removed()
    {
        var sdks = new SdkService();
        var projects = new ProjectService(sdks, new NuGetService());
        var runner = new Runner(projects, sdks, new DbService(projects));
        const string name = "baseline-tests";
        var dir = Path.Combine(Paths.Projects, name);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, ProjectService.CsprojName), "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        try
        {
            Assert.Null(runner.Baseline(name));

            runner.SetBaseline(name, JsonDocument.Parse("""{"at":"2026-01-01","config":"Release","benches":[]}""").RootElement);
            Assert.Equal("Release", new Runner(projects, sdks, new DbService(projects)).Baseline(name)!.Value.GetProperty("config").GetString());

            var tooBig = JsonDocument.Parse($$"""{"x":"{{new string('a', 300_000)}}"}""").RootElement;
            Assert.Equal(400, Assert.Throws<ApiException>(() => runner.SetBaseline(name, tooBig)).Status);

            runner.SetBaseline(name, null);
            Assert.Null(runner.Baseline(name));
        }
        finally { Directory.Delete(dir, true); }
    }
}
