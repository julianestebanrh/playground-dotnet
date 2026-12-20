using System.Security.Cryptography;
using System.Text;

namespace Playground.App.Core;

/// <summary>
/// The API can build and run arbitrary code, so it must be unreachable for any other web page or process:
/// only loopback host names, a per-launch secret delivered as an HttpOnly cookie and a same-origin check on writes.
/// </summary>
public static class Security
{
    public const string CookieName = "pgt";
    public static readonly string Token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
        .Replace('+', '-').Replace('/', '_').TrimEnd('=');

    public static IApplicationBuilder UseLocalOnly(this IApplicationBuilder app) => app.Use(async (ctx, next) =>
    {
        var host = ctx.Request.Host.Host;
        if (host is not ("127.0.0.1" or "localhost" or "[::1]"))
        {
            ctx.Response.StatusCode = 403;
            await ctx.Response.WriteAsync("Forbidden host.");
            return;
        }

        // First navigation carries the token; trade it for a cookie and drop it from the URL.
        if (ctx.Request.Query.TryGetValue("t", out var t) && Equal(t.ToString(), Token))
        {
            ctx.Response.Cookies.Append(CookieName, Token, new CookieOptions
            {
                HttpOnly = true,
                SameSite = SameSiteMode.Strict,
                Path = "/",
            });
            ctx.Response.Redirect(ctx.Request.Path.HasValue ? ctx.Request.Path.Value! : "/");
            return;
        }

        if (!ctx.Request.Cookies.TryGetValue(CookieName, out var cookie) || !Equal(cookie, Token))
        {
            ctx.Response.StatusCode = 401;
            ctx.Response.ContentType = "text/plain; charset=utf-8";
            await ctx.Response.WriteAsync("Unauthorized. Open Playground .NET from the desktop app.");
            return;
        }

        if (!HttpMethods.IsGet(ctx.Request.Method) && !HttpMethods.IsHead(ctx.Request.Method)
            && ctx.Request.Headers.TryGetValue("Origin", out var origin) && origin.Count > 0)
        {
            if (!Uri.TryCreate(origin.ToString(), UriKind.Absolute, out var o) || o.Authority != ctx.Request.Host.Value)
            {
                ctx.Response.StatusCode = 403;
                await ctx.Response.WriteAsync("Cross-origin request blocked.");
                return;
            }
        }

        ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
        ctx.Response.Headers["Referrer-Policy"] = "no-referrer";
        await next();
    });

    static bool Equal(string? a, string? b) =>
        a is not null && b is not null &&
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));
}
