using Playground.App.Core;
using Playground.App.Services;

namespace Playground.App.Api;

/// <summary>Database connections, queries, plans and benchmarks.</summary>
public static partial class Endpoints
{
    static void MapDatabases(RouteGroupBuilder api, DbService db)
    {
        api.MapGet("/db/connections", () => db.All());

        api.MapPost("/db/connections", (AddConnection r) => db.Add(r.Name, r.Provider, r.ConnectionString));
        api.MapDelete("/db/connections/{id}", (string id) => { db.Remove(id); return Results.NoContent(); });
        api.MapPost("/db/test", async (TestRequest r, CancellationToken ct) =>
            r.Id is not null ? await db.TestAsync(r.Id, ct) : await db.TestRawAsync(r.Provider ?? "", r.ConnectionString ?? "", ct));
        api.MapPost("/projects/{name}/explain", async (string name, ExplainRequest r, CancellationToken ct) => await db.ExplainAsync(name, r, ct));
        api.MapPost("/db/explain", async (QueryRequest r, CancellationToken ct) => await db.ExplainConsoleAsync(r.Id ?? "", r.Sql, ct));
        api.MapPost("/db/benchmark", async (QueryRequest r, CancellationToken ct) => await db.BenchmarkAsync(r.Id ?? "", r.Sql, ct));
        api.MapPost("/db/query", async (QueryRequest r, CancellationToken ct) => await db.QueryAsync(r.Id ?? "", r.Sql ?? "", Math.Clamp(r.MaxRows ?? 500, 1, 5000), ct));
        api.MapGet("/db/schema", async (string id, CancellationToken ct) =>
        {
            try { return Results.Ok(await db.SchemaAsync(id, ct)); }
            catch (ApiException) { throw; }
            catch (Exception ex) { return Results.Json(new { error = DbService.Reason(ex).Split('\n')[0] }, statusCode: 502); }
        });
    }
}

public sealed record AddConnection(string Name, string Provider, string ConnectionString);
public sealed record TestRequest(string? Id, string? Provider, string? ConnectionString);
public sealed record QueryRequest(string Id, string Sql, int? MaxRows);
