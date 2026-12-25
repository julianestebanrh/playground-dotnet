using Playground.App.Services;

namespace Playground.App.Api;

/// <summary>Running a project: start, stop, input, history and baseline.</summary>
public static partial class Endpoints
{
    static void MapRuns(RouteGroupBuilder api, Runner runner)
    {
        api.MapPost("/projects/{name}/run", async (HttpContext ctx, string name, RunRequest r) =>
        {
            var session = runner.Start(name, new RunOptions(r.Config, r.TimeoutSec, r.Rebuild));
            using var reg = ctx.RequestAborted.Register(() => session.Cts.Cancel());
            await StreamNdjson(ctx, session.Events.Reader);
        });

        api.MapPost("/projects/{name}/stop", (string name) => new { stopped = runner.Stop(name) });
        api.MapPost("/projects/{name}/stdin", async (string name, StdinRequest r) => new { sent = await runner.SendInputAsync(name, r.Text ?? "", r.Eof) });

        api.MapGet("/projects/{name}/history", (string name) => runner.History(name));
        api.MapGet("/projects/{name}/baseline", (string name) => new { baseline = runner.Baseline(name) });
        api.MapPut("/projects/{name}/baseline", (string name, BaselineRequest r) => { runner.SetBaseline(name, r.Baseline); return Results.NoContent(); });
    }
}

public sealed record RunRequest(string? Config, int? TimeoutSec, bool Rebuild);
public sealed record StdinRequest(string? Text, bool Eof);
public sealed record BaselineRequest(System.Text.Json.JsonElement? Baseline);
