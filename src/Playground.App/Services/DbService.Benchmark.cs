using System.Data.Common;
using System.Diagnostics;
using System.Text.RegularExpressions;
using Playground.App.Core;

namespace Playground.App.Services;

public sealed record BenchmarkQuery(string Sql, int Rows, int Runs, double MinMs, double MedianMs, double P95Ms, List<string> Warnings, string Plan);
public sealed record BenchmarkResult(List<BenchmarkQuery> Queries, double Ms);

/// <summary>Times the SELECTs of the SQL console. A benchmark repeats them many times, so nothing but reading is allowed.</summary>
public sealed partial class DbService
{
    const int MaxBenchmarked = 5;
    const int MaxRuns = 50;
    static readonly TimeSpan BenchmarkLimit = TimeSpan.FromSeconds(60); // connecting, plans, warm-up and timed runs

    /// <summary>How long the timed runs last, all the queries together. Each is timed at least once.</summary>
    public TimeSpan BenchmarkTime { get; set; } = TimeSpan.FromSeconds(3);

    // What a WITH can lead besides a SELECT. replace() is also a function, so only REPLACE INTO counts.
    [GeneratedRegex(@"\b(?:insert|update|delete)\b|\breplace\s+into\b", RegexOptions.IgnoreCase)]
    private static partial Regex WriteKeyword();

    // MySQL writes a file for these even in a read-only transaction.
    [GeneratedRegex(@"\binto\s+(?:outfile|dumpfile)\b", RegexOptions.IgnoreCase)]
    private static partial Regex IntoFile();

    [GeneratedRegex(@"\A(?:select|with)\b", RegexOptions.IgnoreCase)]
    private static partial Regex ReadKeyword();

    public async Task<BenchmarkResult> BenchmarkAsync(string id, string? sql, CancellationToken ct)
    {
        var queries = Selects(sql);
        var (provider, cs) = Resolve(id);
        if (provider is not ("sqlite" or "postgres" or "mysql")) throw new ApiException(400, "Benchmarks are available for SQLite, PostgreSQL and MySQL.");
        var sw = Stopwatch.StartNew();
        var measured = await Within(provider, cs, BenchmarkLimit, "Benchmark", (bounded, token) => Measure(provider, bounded, queries, token), ct);
        return new BenchmarkResult(measured, sw.Elapsed.TotalMilliseconds);
    }

    /// <summary>
    /// The queries in the text, split at every ';'. One inside a string leaves pieces that are refused or that the
    /// database rejects. Read-only mode is what stops a write; this check says so before anything runs.
    /// </summary>
    static List<string> Selects(string? sql)
    {
        const string OnlyReads = "Benchmark only runs SELECT queries: repeating anything else could change your data.";
        var queries = new List<string>();
        foreach (var piece in (sql ?? "").Split(';'))
        {
            if (piece.Contains("/*!", StringComparison.Ordinal)) throw new ApiException(400, OnlyReads);
            var statement = piece[FirstKeyword(piece)..].Trim();
            if (statement.Length == 0) continue;
            var reads = ReadKeyword().IsMatch(statement) && !IntoFile().IsMatch(statement)
                && (statement.StartsWith("select", StringComparison.OrdinalIgnoreCase) || !WriteKeyword().IsMatch(statement));
            if (!reads) throw new ApiException(400, OnlyReads);
            queries.Add(statement);
        }
        if (queries.Count == 0) throw new ApiException(400, "Write or select at least one SELECT to benchmark.");
        if (queries.Count > MaxBenchmarked) throw new ApiException(400, $"Compare at most {MaxBenchmarked} queries at a time.");
        return queries;
    }

    async Task<List<BenchmarkQuery>> Measure(string provider, string cs, List<string> queries, CancellationToken ct)
    {
        // Plans first: a query the database rejects is refused before anything is timed.
        var plans = new List<ResultSet>();
        foreach (var query in queries) plans.Add(await Plan(provider, cs, query, [], ct));

        if (provider == "sqlite") cs = ReadOnlyIfThere(cs);
        await using var conn = Create(provider, cs);
        await conn.OpenAsync(ct);
        if (provider != "sqlite")
            await Exec(conn, provider == "postgres" ? "BEGIN READ ONLY" : "START TRANSACTION READ ONLY", ct);
        try
        {
            // A first run of each only fills the database's caches. The timed ones take turns, starting with a
            // different query each round, so that none has the better moment to itself.
            var rows = new int[queries.Count];
            for (var i = 0; i < queries.Count; i++) rows[i] = (await Timed(conn, queries[i], ct)).Rows;
            var times = queries.Select(_ => new List<double>()).ToArray();
            var watch = Stopwatch.StartNew();
            for (var round = 0; round < MaxRuns && (round == 0 || watch.Elapsed < BenchmarkTime); round++)
                for (var n = 0; n < queries.Count; n++)
                {
                    var i = (round + n) % queries.Count;
                    times[i].Add((await Timed(conn, queries[i], ct)).Ms);
                }
            return queries.Select((query, i) =>
            {
                var sorted = times[i].Order().ToList();
                var median = (sorted[(sorted.Count - 1) / 2] + sorted[sorted.Count / 2]) / 2;
                return new BenchmarkQuery(query, rows[i], sorted.Count, sorted[0], median, sorted[(int)Math.Ceiling(sorted.Count * 0.95) - 1],
                    PlanWarnings(provider, plans[i]), string.Join("\n", plans[i].Rows.Select(r => string.Join("  ", r))));
            }).ToList();
        }
        finally
        {
            if (provider != "sqlite") await Rollback(conn);
        }
    }

    static async Task<(int Rows, double Ms)> Timed(DbConnection conn, string sql, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested(); // SQLite does not watch the token while it works
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.CommandTimeout = 55;
        var rows = 0;
        var watch = Stopwatch.StartNew();
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            // Every value is read: a query that brings more than it needs has to pay for it.
            var values = new object[reader.FieldCount];
            while (await reader.ReadAsync(ct)) { reader.GetValues(values); rows++; }
        }
        return (rows, watch.Elapsed.TotalMilliseconds);
    }
}
