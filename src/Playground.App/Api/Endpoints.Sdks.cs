using System.Threading.Channels;
using Playground.App.Core;
using Playground.App.Services;

namespace Playground.App.Api;

/// <summary>.NET SDKs: list, install and uninstall.</summary>
public static partial class Endpoints
{
    static void MapSdks(RouteGroupBuilder api, SdkService sdks)
    {
        api.MapGet("/sdks", () => new { installed = sdks.Installed(), defaultSdk = sdks.Default()?.Version, root = Paths.DotnetRoot });

        api.MapGet("/sdks/available", async (CancellationToken ct) =>
        {
            var (channels, offline) = await sdks.AvailableAsync(ct);
            return new { channels, offline };
        });

        api.MapPost("/sdks/install", async (HttpContext ctx, InstallSdk r) =>
        {
            var channel = Channel.CreateUnbounded<object>();
            _ = Task.Run(async () =>
            {
                try
                {
                    var result = await sdks.InstallAsync(r.Request, r.Preview, s => channel.Writer.TryWrite(new { t = "log", s }),
                        p => channel.Writer.TryWrite(new { t = "progress", phase = p.Phase, bytes = p.Bytes, total = p.Total }), ctx.RequestAborted);
                    channel.Writer.TryWrite(new { t = "done", ok = result.Ok, upToDate = result.UpToDate, installed = sdks.Installed() });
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

        api.MapDelete("/sdks/{version}", (string version) => { sdks.Uninstall(version); return sdks.Installed(); });
    }
}

public sealed record InstallSdk(string Request, bool Preview);
