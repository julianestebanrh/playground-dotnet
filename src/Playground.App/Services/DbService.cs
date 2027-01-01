using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using MySqlConnector;
using Npgsql;
using Playground.App.Core;

namespace Playground.App.Services;

public sealed class DockerInfo
{
    public string Container { get; set; } = "";
    public string Image { get; set; } = "";
    public int Port { get; set; }
    public string Kind { get; set; } = "";
}

public sealed class ConnectionInfo
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Provider { get; set; } = "sqlite"; // sqlite | postgres | mysql | sqlserver
    public string ConnectionString { get; set; } = "";
    public DockerInfo? Docker { get; set; }
    public DateTime Created { get; set; } = DateTime.UtcNow;
}

public sealed record TestResult(bool Ok, double Ms, string? Version, string? Error);
public sealed record Col(string Name, string Type);
public sealed record ResultSet(List<Col> Columns, List<object?[]> Rows, bool Truncated, int Affected);
public sealed record QueryResult(List<ResultSet> Sets, double Ms, string? Error, List<string>? Warnings = null);
public sealed record TableInfo(string Name, string Kind, List<ColumnInfo> Columns);
public sealed record ColumnInfo(string Name, string Type, bool Pk, bool Nullable);

/// <summary>Saved connections, SQL console and schema browsing. Uses the real ADO.NET providers, so what works here works in your code.</summary>
public sealed partial class DbService(ProjectService projects)
{
    static readonly object Gate = new();
    public static readonly string[] Providers = ["sqlite", "postgres", "mysql", "sqlserver"];

    [GeneratedRegex(@"[^a-z0-9]+")]
    private static partial Regex Slug();

    // ───────────────────────────── store ─────────────────────────────

    public List<ConnectionInfo> All()
    {
        lock (Gate)
        {
            if (!File.Exists(Paths.ConnectionsFile)) return [];
            try { return JsonSerializer.Deserialize<List<ConnectionInfo>>(File.ReadAllText(Paths.ConnectionsFile), Net.Json) ?? []; }
            catch { return []; }
        }
    }

    void Persist(List<ConnectionInfo> list)
    {
        lock (Gate)
            Paths.WriteSecret(Paths.ConnectionsFile, JsonSerializer.Serialize(list, new JsonSerializerOptions(Net.Json) { WriteIndented = true }));
    }

    public ConnectionInfo Add(string name, string provider, string connectionString, DockerInfo? docker = null)
    {
        provider = provider.ToLowerInvariant();
        if (!Providers.Contains(provider) || provider == "sqlite" && docker is not null) throw new ApiException(400, "Unknown provider.");
        if (string.IsNullOrWhiteSpace(connectionString)) throw new ApiException(400, "Connection string is required.");
        var list = All();
        var slug = Slug().Replace(name.ToLowerInvariant(), "-").Trim('-');
        if (slug.Length == 0) slug = provider;
        var id = slug;
        for (var i = 2; list.Any(c => c.Id == id); i++) id = $"{slug}-{i}";
        var info = new ConnectionInfo { Id = id, Name = string.IsNullOrWhiteSpace(name) ? id : name.Trim(), Provider = provider, ConnectionString = connectionString, Docker = docker };
        projects.UnlinkDatabase(id); // removals did not always unlink: a new connection never starts linked
        Persist([.. All(), info]);
        return info;
    }

    public void Remove(string id)
    {
        if (Find(id) is null) throw new ApiException(404, "Connection not found.");
        // The id comes from the name, so a later connection can get it again and must not inherit these links.
        projects.UnlinkDatabase(id);
        Persist([.. All().Where(c => c.Id != id)]);
    }

    public ConnectionInfo? Find(string id) => All().FirstOrDefault(c => c.Id == id);

    /// <summary>The database kinds with a server template, as that template's error names them.</summary>
    static readonly Dictionary<string, string> ServerKinds = new() { ["postgres"] = "PostgreSQL", ["mysql"] = "MySQL", ["sqlserver"] = "SQL Server" };

    /// <summary>Environment variables that expose linked databases to the user's program (see Pg.Connection).</summary>
    public Dictionary<string, string?> EnvFor(ProjectInfo project, string dir)
    {
        var env = new Dictionary<string, string?>
        {
            ["PG_SQLITE"] = Path.Combine(dir, "data.db"),
            ["PG_PROJECT_DIR"] = dir,
        };
        // A server template drops and recreates its database: its default is never a database of another kind.
        var kind = Templates.All.FirstOrDefault(t => t.Id == project.Template)?.Db;
        if (kind is not null && !ServerKinds.ContainsKey(kind)) kind = null;
        var all = All();
        ConnectionInfo? fallback = null;
        foreach (var id in project.Connections)
        {
            var c = all.FirstOrDefault(x => x.Id == id);
            if (c is null) continue;
            var key = Norm(c.Name);
            env["PG_CONN_" + key] = c.ConnectionString;
            env["PG_PROVIDER_" + key] = c.Provider;
            if (fallback is null && (kind is null || c.Provider == kind))
            {
                fallback = c;
                env["PG_CONN_DEFAULT"] = c.ConnectionString;
                env["PG_PROVIDER_DEFAULT"] = c.Provider;
            }
        }
        if (kind is not null)
        {
            // Written again: a connection of another kind that is named "default" uses the same variables.
            env["PG_CONN_DEFAULT"] = fallback?.ConnectionString;
            env["PG_PROVIDER_DEFAULT"] = fallback?.Provider;
            if (fallback is null) env["PG_DEFAULT_NEEDS"] = ServerKinds[kind];
        }
        return env;
    }

    static string Norm(string name) => new(name.ToUpperInvariant().Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray());

    // ───────────────────────────── connect ─────────────────────────────

    /// <summary>"sqlite:{project}" addresses a project's data.db; anything else is a saved connection id.</summary>
    (string Provider, string Cs) Resolve(string id)
    {
        if (id.StartsWith("sqlite:", StringComparison.Ordinal))
        {
            var dir = projects.Dir(id["sqlite:".Length..]);
            return ("sqlite", $"Data Source={Path.Combine(dir, "data.db")}");
        }
        var c = Find(id) ?? throw new ApiException(404, "Connection not found.");
        return (c.Provider, c.ConnectionString);
    }

    static DbConnection Create(string provider, string cs) => provider switch
    {
        // No pooling: a pooled connection keeps the file open, and on Windows the program cannot recreate its data.db.
        "sqlite" => new SqliteConnection(new SqliteConnectionStringBuilder(cs) { Pooling = false }.ConnectionString),
        "postgres" => new NpgsqlConnection(cs),
        "mysql" => new MySqlConnection(cs),
        "sqlserver" => new SqlConnection(cs),
        _ => throw new ApiException(400, "Unknown provider."),
    };

    public async Task<TestResult> TestAsync(string id, CancellationToken ct)
        => await TestRawAsync(Resolve(id).Provider, Resolve(id).Cs, ct);

    public async Task<TestResult> TestRawAsync(string provider, string cs, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            var limit = TimeSpan.FromSeconds(12);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(limit);
            var version = await OnConnection(provider, cs, limit, async (conn, driver) =>
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = "select 1";
                await cmd.ExecuteScalarAsync(driver);
                return conn.ServerVersion;
            }, timeout.Token);
            return new TestResult(true, sw.Elapsed.TotalMilliseconds, version, null);
        }
        catch (Exception ex)
        {
            // A MySQL or SQL Server test past its limit is stopped by the console: what that throws does not say why.
            var late = provider is "mysql" or "sqlserver" && ex is OperationCanceledException && !ct.IsCancellationRequested;
            return new TestResult(false, sw.Elapsed.TotalMilliseconds, null, late ? TooSlow : Reason(ex).Split('\n')[0]);
        }
    }

    /// <summary>Runs one statement against an unsaved connection string. Returns an error message, or null on success.</summary>
    public async Task<string?> ExecRawAsync(string provider, string connectionString, string sql, CancellationToken ct)
    {
        try
        {
            await using var conn = Create(provider, connectionString);
            await conn.OpenAsync(ct);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            cmd.CommandTimeout = 30;
            await cmd.ExecuteNonQueryAsync(ct);
            return null;
        }
        catch (Exception ex) { return ex.Message.Split('\n')[0]; }
    }

    // ───────────────────────────── SQL console ─────────────────────────────

    /// <summary>For connecting and running a whole script.</summary>
    public TimeSpan ConsoleLimit { get; set; } = TimeSpan.FromSeconds(60);

    public async Task<QueryResult> QueryAsync(string id, string sql, int maxRows, CancellationToken ct)
    {
        var (provider, cs) = Resolve(id);
        var sw = Stopwatch.StartNew();
        if (provider == "postgres" && CopiesToClient(sql)) return new QueryResult([], sw.Elapsed.TotalMilliseconds, NoCopyOut);
        // A MySQL driver cannot be told to give up on a run without sending a "kill" of its own. So an answer does not
        // wait for a run that could not be stopped: it goes on, and closes its connection once the server is done.
        var unanswered = new TaskCompletionSource<QueryResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = RunScript(provider, cs, sql, maxRows, sw, unanswered, ct);
        await Task.WhenAny(run, unanswered.Task);
        // An answer given just before the run ended is the one that knows the script may still be running.
        return await (unanswered.Task.IsCompleted ? unanswered.Task : run);
    }

    async Task<QueryResult> RunScript(string provider, string cs, string sql, int maxRows, Stopwatch sw,
        TaskCompletionSource<QueryResult> unanswered, CancellationToken ct)
    {
        var sets = new List<ResultSet>();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            timeout.CancelAfter(ConsoleLimit);
            cs = ForConsole(provider, cs);
            if (provider == "mysql") RefuseUnreadableFiles(cs, sql);
            var (opened, reach) = await OpenForConsole(provider, cs, timeout.Token);
            await using var conn = opened;
            await ReloadTypes(conn, cs, sql, timeout.Token);
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
            StopWhenCancelled(conn, stop.Token);
            var session = await SessionOf(conn, ConsoleLimit, timeout.Token);
            await using var ready = await ReadyToEnd(conn, reach, session, sql, timeout.Token);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            if (cmd is SqlCommand server && !string.IsNullOrWhiteSpace(sql)) RunUntilFirstError(server, sql);
            // A driver's own time limit sends one cancel, which can be lost, and MySqlConnector's only interrupts the
            // statement, which a "sleep" survives. The console's limit stops the run, so theirs is past it: it is what
            // is left when the server stops answering.
            // SQLite's is how long it waits for a lock, which no stop interrupts: it has to end inside the minute.
            cmd.CommandTimeout = conn is SqliteConnection ? 55 : (int)ConsoleLimit.TotalSeconds + 30;
            // MySqlConnector is given no token: cancelled, it sends a "kill" without knowing which server gets it. Npgsql's
            // cancel waits, for a script that catches it, so that the session can be ended first.
            using var abandoned = new CancellationTokenSource();
            using var late = timeout.Token.Register(() => abandoned.CancelAfter(TimeSpan.FromSeconds(5)));
            var watched = conn is MySqlConnection ? CancellationToken.None : ready is not null ? abandoned.Token : timeout.Token;
            using var done = new CancellationTokenSource();
            var halting = HaltWhenCancelled(conn, cmd, reach, session, ready, timeout.Token, done.Token, AnswerWithoutTheRun);
            try
            {
                timeout.Token.ThrowIfCancellationRequested();
                await using var reader = await cmd.ExecuteReaderAsync(watched);
                try
                {
                    do
                    {
                        var cols = Enumerable.Range(0, reader.FieldCount)
                            .Select(i => new Col(reader.GetName(i), TypeName(reader, i))).ToList();
                        var rows = new List<object?[]>();
                        var truncated = false;
                        while (await reader.ReadAsync(watched))
                        {
                            if (rows.Count >= maxRows) { truncated = true; break; }
                            var row = new object?[reader.FieldCount];
                            var unreadable = false;
                            for (var i = 0; i < row.Length; i++) row[i] = Cell(Value(reader, i, ref unreadable));
                            // It may be of a type made since the driver loaded them, or hold one.
                            if (unreadable && conn is NpgsqlConnection) staleTypes[cs] = true;
                            rows.Add(row);
                        }
                        lock (sets) sets.Add(new ResultSet(cols, rows, truncated, reader.RecordsAffected));
                        if (truncated) while (await reader.ReadAsync(watched)) { }
                    } while (sets.Count < 8 && await reader.NextResultAsync(watched));
                    // Statements after the last result shown still run here, inside the time limit. Their rows are read
                    // too: SQLite finds some errors only when it gets to the row.
                    while (await reader.NextResultAsync(watched))
                        while (await reader.ReadAsync(watched)) { }
                    // A statement that returns no rows has no result of its own when another one does (a delete after a
                    // select), so the rows the whole script changed are told first, above any rows. -1 means it only read.
                    if (reader.RecordsAffected >= 0)
                        lock (sets)
                        {
                            sets.RemoveAll(s => s.Columns.Count == 0);
                            sets.Insert(0, new ResultSet([], [], false, reader.RecordsAffected));
                        }
                    return new QueryResult(sets, sw.Elapsed.TotalMilliseconds, null);
                }
                catch
                {
                    // Disposing the reader runs what is left of its script, which must not run after a failed row.
                    stop.Cancel();
                    throw;
                }
            }
            finally
            {
                done.Cancel();
                await halting;
            }
        }
        catch (Exception ex)
        {
            // Past the limit, what the driver says is only how it was stopped.
            var outOfTime = timeout.IsCancellationRequested && !ct.IsCancellationRequested;
            return new QueryResult(sets, sw.Elapsed.TotalMilliseconds, outOfTime ? TooSlow : Reason(ex));
        }

        // Called once the run is stopped and its driver still has not returned.
        void AnswerWithoutTheRun(bool ended)
        {
            var why = ct.IsCancellationRequested ? "The run was stopped." : TooSlow;
            lock (sets) unanswered.TrySetResult(new([.. sets], sw.Elapsed.TotalMilliseconds, ended ? why : $"{why} {StillRunning}"));
        }
    }

    /// <summary>
    /// SQLite does not watch the token while it works, so it asks every so often whether to go on. An interrupt sent
    /// to it would be lost while the statement waits for a lock, and the statement would run on once it had it.
    /// Disposing a reader runs what is left of its script, so no further statement may be prepared either (the
    /// token is also cancelled when a script fails, for that reason). And a
    /// write too short to be asked may get the lock it waited for after the stop, so nothing is committed then.
    /// </summary>
    static void StopWhenCancelled(DbConnection conn, CancellationToken ct)
    {
        if (conn is not SqliteConnection sqlite) return;
        SQLitePCL.raw.sqlite3_progress_handler(sqlite.Handle, 10_000, _ => ct.IsCancellationRequested ? 1 : 0, null);
        SQLitePCL.raw.sqlite3_commit_hook(sqlite.Handle, _ => ct.IsCancellationRequested ? 1 : 0, null);
        SQLitePCL.raw.sqlite3_set_authorizer(sqlite.Handle,
            (object _, int _, SQLitePCL.utf8z _, SQLitePCL.utf8z _, SQLitePCL.utf8z _, SQLitePCL.utf8z _) =>
                ct.IsCancellationRequested ? SQLitePCL.raw.SQLITE_DENY : SQLitePCL.raw.SQLITE_OK, null);
    }

    static string TypeName(DbDataReader r, int i)
    {
        try
        {
            var type = r.GetFieldType(i);
            return type == typeof(Dictionary<string, string>) ? "hstore" : type?.Name ?? "";
        }
        catch { return ""; }
    }

    static object? Cell(object? v) => v switch
    {
        null => null,
        string s => Cut(s),
        bool or int or short or byte or sbyte or ushort or uint => v,
        // Not Math.Abs, which throws on the smallest one.
        long l => l is > 9_007_199_254_740_991L or < -9_007_199_254_740_991L ? l.ToString() : l,
        ulong ul => ul > 9_007_199_254_740_991UL ? ul.ToString() : ul,
        float f => double.IsFinite(f) ? f : f.ToString(),
        double d => double.IsFinite(d) ? d : d.ToString(),
        decimal m => m.ToString(System.Globalization.CultureInfo.InvariantCulture),
        DateTime dt => dt.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFF").TrimEnd('.'),
        DateTimeOffset dto => dto.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFF zzz"),
        byte[] bytes => "0x" + Convert.ToHexString(bytes.AsSpan(0, Math.Min(bytes.Length, 32))) + (bytes.Length > 32 ? "…" : ""),
        Guid g => g.ToString(),
        TimeSpan ts => ts.ToString(),
        System.Collections.BitArray bits => Cut(Bits(bits)),
        Dictionary<string, string?> pairs => Cut(HstoreText(pairs)),
        Array array => Cut(ArrayText(array)),
        _ => v.ToString(),
    };

    // ───────────────────────────── schema ─────────────────────────────

    public Task<List<TableInfo>> SchemaAsync(string id, CancellationToken ct)
    {
        var (provider, cs) = Resolve(id);
        return OnConnection(provider, cs, ConsoleLimit, (conn, driver) => ReadSchema(provider, conn, driver, ct), ct);
    }

    // The driver's token is not the one that stops the read, which is asked before each statement.
    static async Task<List<TableInfo>> ReadSchema(string provider, DbConnection conn, CancellationToken driver, CancellationToken ct)
    {
        var tables = new Dictionary<string, TableInfo>();

        async Task<List<object?[]>> Run(string sql)
        {
            ct.ThrowIfCancellationRequested();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            await using var r = await cmd.ExecuteReaderAsync(driver);
            var rows = new List<object?[]>();
            while (await r.ReadAsync(driver))
            {
                var row = new object?[r.FieldCount];
                r.GetValues(row!);
                rows.Add(row.Select(x => x is DBNull ? null : x).ToArray());
            }
            return rows;
        }

        if (provider == "sqlite")
        {
            foreach (var t in await Run("select name, type from sqlite_master where type in ('table','view') and name not like 'sqlite_%' order by name"))
            {
                var name = (string)t[0]!;
                var cols = (await Run($"pragma table_info(\"{name.Replace("\"", "\"\"")}\")"))
                    .Select(c => new ColumnInfo((string)c[1]!, ((string?)c[2]) ?? "", Convert.ToInt32(c[5]) > 0, Convert.ToInt32(c[3]) == 0)).ToList();
                tables[name] = new TableInfo(name, (string)t[1]!, cols);
            }
            return tables.Values.ToList();
        }

        var schemaFilter = provider switch
        {
            "postgres" => "table_schema not in ('pg_catalog','information_schema')",
            "mysql" => "table_schema = database()",
            _ => "table_schema not in ('sys','INFORMATION_SCHEMA')",
        };
        var defaults = provider switch { "postgres" => "public", "sqlserver" => "dbo", _ => "" };

        string Full(object? schema, object? table) =>
            provider == "mysql" || Convert.ToString(schema) == defaults ? Convert.ToString(table)! : $"{schema}.{table}";

        foreach (var t in await Run($"select table_schema, table_name, table_type from information_schema.tables where {schemaFilter} order by 1, 2"))
        {
            var name = Full(t[0], t[1]);
            tables[name] = new TableInfo(name, Convert.ToString(t[2])!.Contains("VIEW", StringComparison.OrdinalIgnoreCase) ? "view" : "table", []);
        }
        foreach (var c in await Run($"select table_schema, table_name, column_name, data_type, is_nullable from information_schema.columns where {schemaFilter} order by table_schema, table_name, ordinal_position"))
            if (tables.TryGetValue(Full(c[0], c[1]), out var ti))
                ti.Columns.Add(new ColumnInfo(Convert.ToString(c[2])!, Convert.ToString(c[3]) ?? "", false, string.Equals(Convert.ToString(c[4]), "YES", StringComparison.OrdinalIgnoreCase)));

        try
        {
            var pkSql = provider == "mysql"
                ? "select table_schema, table_name, column_name from information_schema.key_column_usage where constraint_name = 'PRIMARY' and table_schema = database()"
                : "select kcu.table_schema, kcu.table_name, kcu.column_name from information_schema.table_constraints tc " +
                  "join information_schema.key_column_usage kcu on kcu.constraint_name = tc.constraint_name and kcu.table_schema = tc.table_schema " +
                  "where tc.constraint_type = 'PRIMARY KEY'";
            foreach (var k in await Run(pkSql))
                if (tables.TryGetValue(Full(k[0], k[1]), out var ti))
                {
                    var i = ti.Columns.FindIndex(x => x.Name == Convert.ToString(k[2]));
                    if (i >= 0) ti.Columns[i] = ti.Columns[i] with { Pk = true };
                }
        }
        // Primary keys are a nicety, but a read stopped or out of time must not pass for a schema without keys.
        // For SQL Server, the limit is in the driver's token.
        catch (Exception e) when (provider is "sqlite" or "postgres"
            || !ct.IsCancellationRequested && !driver.IsCancellationRequested
            && e is not (MySqlException { ErrorCode: MySqlErrorCode.CommandTimeoutExpired } or SqlException { Number: -2 })) { }

        return tables.Values.ToList();
    }

    // ───────────────────────────── helpers for Docker ─────────────────────────────

    public static string BuildConnectionString(string kind, int port, string password) => kind switch
    {
        "postgres" => $"Host=127.0.0.1;Port={port};Database=playground;Username=postgres;Password={password}",
        "mysql" => $"Server=127.0.0.1;Port={port};Database=playground;User=root;Password={password}",
        "sqlserver" => $"Server=127.0.0.1,{port};Database=playground;User Id=sa;Password={password};TrustServerCertificate=True;Encrypt=False",
        _ => throw new ApiException(400, "Unknown database kind."),
    };
}
