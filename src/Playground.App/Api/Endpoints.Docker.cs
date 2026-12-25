using System.Threading.Channels;
using Playground.App.Services;

namespace Playground.App.Api;

/// <summary>Database containers managed through Docker.</summary>
public static partial class Endpoints
{
    static void MapDocker(RouteGroupBuilder api, DockerService docker, ProjectService projects)
    {
        api.MapGet("/docker/status", async (CancellationToken ct) => await docker.StatusAsync(ct));
        api.MapGet("/docker/kinds", () => DockerService.Kinds);
        api.MapGet("/docker/containers", async (CancellationToken ct) => await docker.ListAsync(ct));

        api.MapPost("/docker/create", async (HttpContext ctx, CreateContainer r) =>
        {
            var channel = Channel.CreateUnbounded<object>();
            _ = Task.Run(async () =>
            {
                try
                {
                    var conn = await docker.CreateAsync(r.Kind, r.Name ?? "", r.AcceptEula, s => channel.Writer.TryWrite(new { t = "log", s }), ctx.RequestAborted);
                    if (conn is not null && r.Project is not null)
                    {
                        var info = projects.Get(r.Project);
                        projects.UpdateSettings(r.Project, new ProjectService.SettingsPatch(null, null, [.. info.Connections, conn.Id], null));
                    }
                    channel.Writer.TryWrite(new { t = "done", ok = conn is not null, connection = conn });
                }
                catch (Exception ex)
                {
                    channel.Writer.TryWrite(new { t = "log", s = ex.Message + "\n" });
                    channel.Writer.TryWrite(new { t = "done", ok = false });
                }
                finally { channel.Writer.TryComplete(); }
            });
            await StreamNdjson(ctx, channel.Reader);
        });

        api.MapPost("/docker/{container}/{action}", async (string container, string action, CancellationToken ct) =>
        {
            var (ok, output) = await docker.ActAsync(container, action, ct);
            return new { ok, output };
        });
    }
}

public sealed record CreateContainer(string Kind, string? Name, bool AcceptEula, string? Project);
