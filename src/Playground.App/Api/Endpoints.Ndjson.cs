using System.Text.Json;
using System.Threading.Channels;
using Playground.App.Core;

namespace Playground.App.Api;

/// <summary>Streams events to the page as newline-delimited JSON.</summary>
public static partial class Endpoints
{
    static async Task StreamNdjson(HttpContext ctx, ChannelReader<object> reader)
    {
        ctx.Response.ContentType = "application/x-ndjson; charset=utf-8";
        ctx.Response.Headers.CacheControl = "no-store";
        ctx.Response.Headers["X-Accel-Buffering"] = "no";
        var body = ctx.Response.Body;
        var newline = "\n"u8.ToArray();
        try
        {
            while (await reader.WaitToReadAsync(ctx.RequestAborted))
            {
                while (reader.TryRead(out var ev))
                {
                    await JsonSerializer.SerializeAsync(body, ev, ev.GetType(), Net.Json, ctx.RequestAborted);
                    await body.WriteAsync(newline, ctx.RequestAborted);
                }
                await body.FlushAsync(ctx.RequestAborted);
            }
        }
        catch (OperationCanceledException) { }
    }
}
