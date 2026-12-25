using Playground.App.Services;

namespace Playground.App.Api;

/// <summary>The HTTP surface: the page and everything under /api, one file per area.</summary>
public static partial class Endpoints
{
    public static void Map(WebApplication app)
    {
        var sdks = app.Services.GetRequiredService<SdkService>();
        var nuget = app.Services.GetRequiredService<NuGetService>();
        var projects = app.Services.GetRequiredService<ProjectService>();
        var runner = app.Services.GetRequiredService<Runner>();
        var db = app.Services.GetRequiredService<DbService>();
        var docker = app.Services.GetRequiredService<DockerService>();
        var code = app.Services.GetRequiredService<CodeService>();
        var prefs = app.Services.GetRequiredService<PreferencesService>();

        var api = app.MapGroup("/api");

        MapApp(app, api, sdks, projects, prefs);
        MapProjects(api, projects, runner, code);
        MapFiles(api, projects);
        MapPackages(api, sdks, nuget, projects, runner);
        MapCode(api, runner, code);
        MapRuns(api, runner);
        MapSdks(api, sdks);
        MapDatabases(api, db);
        MapDocker(api, docker, projects);
    }
}
