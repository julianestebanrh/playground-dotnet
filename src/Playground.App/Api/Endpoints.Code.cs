using Playground.App.Services;

namespace Playground.App.Api;

/// <summary>C# language services (Roslyn).</summary>
public static partial class Endpoints
{
    static void MapCode(RouteGroupBuilder api, Runner runner, CodeService code)
    {
        api.MapPost("/projects/{name}/code/open", (string name) =>
        {
            // The build starts once the references are restored; stopping the warm-up stops both.
            _ = runner.WarmAsync(name, ct => code.Open(name, ct));
            return new { ok = true };
        });
        api.MapPost("/projects/{name}/code/complete", async (string name, CodeRequest r, CancellationToken ct) =>
            await code.CompleteAsync(name, r.Path ?? "", r.Text ?? "", r.Offset, r.Trigger, ct));
        api.MapPost("/projects/{name}/code/resolve", async (string name, ResolveRequest r, CancellationToken ct) =>
            await code.ResolveAsync(name, r.Rid, r.Index, ct));
        api.MapPost("/projects/{name}/code/hover", async (string name, CodeRequest r, CancellationToken ct) =>
            await code.HoverAsync(name, r.Path ?? "", r.Text ?? "", r.Offset, ct));
        api.MapPost("/projects/{name}/code/signature", async (string name, CodeRequest r, CancellationToken ct) =>
            await code.SignatureAsync(name, r.Path ?? "", r.Text ?? "", r.Offset, ct));
        api.MapPost("/projects/{name}/code/format", async (string name, CodeRequest r, CancellationToken ct) =>
            await code.FormatAsync(name, r.Path ?? "", r.Text ?? "", ct));
        api.MapPost("/projects/{name}/code/fixes", async (string name, CodeRequest r, CancellationToken ct) =>
            await code.FixesAsync(name, r.Path ?? "", r.Text ?? "", r.Offset, r.End ?? r.Offset, ct));
        api.MapPost("/projects/{name}/code/diagnostics", async (string name, CodeRequest r, CancellationToken ct) =>
            await code.DiagnosticsAsync(name, r.Path ?? "", r.Text ?? "", ct));
    }
}

public sealed record CodeRequest(string? Path, string? Text, int Offset, string? Trigger, int? End = null);
public sealed record ResolveRequest(int Rid, int Index);
