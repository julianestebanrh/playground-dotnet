using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using MySqlConnector;
using Npgsql;
using Playground.App.Core;

namespace Playground.App.Services;

/// <summary>Where a captured query ran: a SQLite file, or a server without its credentials.</summary>
public sealed record QueryTarget(string? Provider, string? Server, string? Port, string? Database, string? File);
public sealed record QueryArg(string? Name, string? Type, string? DbType, string? Value);
public sealed record ExplainRequest(string? Sql, QueryTarget? Target, List<QueryArg>? Args, int ParamCount);

/// <summary>Estimated plans for the queries a program ran. Nothing here may run the query itself.</summary>
public sealed partial class DbService
{
    [GeneratedRegex(@"\A(?:select|with|insert|update|delete|replace)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Explainable();

    // What a WITH can lead besides a SELECT. A column or string that merely says so only costs the read-only lock.
    [GeneratedRegex(@"\b(?:update|delete)\b", RegexOptions.IgnoreCase)]
    private static partial Regex UpdateOrDelete();

    public TimeSpan PlanTimeout { get; set; } = TimeSpan.FromSeconds(30);

    public async Task<ResultSet> ExplainAsync(string project, ExplainRequest request, CancellationToken ct)
    {
        var asked = request.Target?.Provider ?? "";
        var changes = asked == "sqlserver" ? SavedChanges(request.Sql) : null;
        var sql = changes ?? SingleQuery(asked, request.Sql);
        var args = request.Args ?? [];
        if (args.Count != request.ParamCount || args.Any(a => a is null))
            throw new ApiException(400, "This query's parameter values were not captured, so its plan cannot be asked for.");
        var target = request.Target;
        var (provider, cs) = target?.Provider switch
        {
            "sqlite" => ("sqlite", ReadOnlySqlite(project, target.File)),
            "postgres" or "mysql" or "sqlserver" => (target.Provider, SavedConnection(target)),
            _ => throw new ApiException(400, NoPlans),
        };
        return await PlanWithin(provider, cs, sql, args, ct, changes is not null);
    }

    /// <summary>The SQL console's Explain: one statement, on the database the console is open on.</summary>
    public async Task<QueryResult> ExplainConsoleAsync(string id, string? sql, CancellationToken ct)
    {
        var (provider, cs) = Resolve(id);
        var statement = SingleQuery(provider, sql);
        var sw = Stopwatch.StartNew();
        var plan = await PlanWithin(provider, cs, statement, [], ct);
        return new QueryResult([plan], sw.Elapsed.TotalMilliseconds, null, PlanWarnings(provider, plan));
    }

    const string NoPlans = "Plans of a program's queries are available for SQLite, PostgreSQL, MySQL and SQL Server.";
    const string NoSingleStatement = "Only a single SELECT, INSERT, UPDATE or DELETE can be explained.";

    /// <summary>Asks for the plan within <see cref="PlanTimeout"/>, with any failure worded for the person.</summary>
    Task<ResultSet> PlanWithin(string provider, string cs, string sql, List<QueryArg> args, CancellationToken ct, bool changes = false) =>
        Within(provider, cs, PlanTimeout, "Explain", (bounded, token) => Plan(provider, bounded, sql, args, token, changes: changes), ct);

    const string TooSlow = "The database did not answer in time.";

    /// <summary>
    /// What the driver says went wrong. Npgsql words an answer that ran out of time as a broken stream, so that one is
    /// said here. Its other timeouts (connecting, waiting for the pool) say what was waited for, and are kept.
    /// </summary>
    internal static string Reason(Exception ex) => ex is NpgsqlException
    {
        InnerException: TimeoutException,
        Message: "Exception while reading from stream" or "Exception while writing to stream",
    } ? TooSlow : ex.Message;

    /// <summary>Runs work on a database within a limit, with any failure worded for the person.</summary>
    static async Task<T> Within<T>(string provider, string cs, TimeSpan limit, string what,
        Func<string, CancellationToken, Task<T>> work, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(limit);
        // A MySQL statement is ended from outside, and its answer says whether it was: it is waited for a little longer.
        using var patience = new CancellationTokenSource();
        using var late = timeout.Token.Register(() => patience.CancelAfter(TimeSpan.FromSeconds(15)));
        try
        {
            // Not every driver watches the token while it connects, so the wait has its own limit, and so does the
            // connect: given up on, it would otherwise go on until the limit of the saved connection.
            var bounded = ConnectingWithin(provider, cs, limit);
            return await Task.Run(() => work(bounded, timeout.Token))
                .WaitAsync(provider == "mysql" ? patience.Token : timeout.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ApiException(400, TooSlow);
        }
        catch (Exception ex) when (ex is not (ApiException or OperationCanceledException))
        {
            // Whatever the driver throws (a value it cannot send, say) is the reason there is no result. What the
            // database did not report may be a bug here, so it is also written down, with where it happened.
            if (ex is not DbException) Console.Error.WriteLine($"{what} failed: {ex}");
            throw new ApiException(400, Reason(ex).Split('\n')[0]);
        }
    }

    /// <summary>
    /// The connection string with its connect limit (none, when 0) lowered to a second past <paramref name="limit"/>.
    /// The second lets the wait's own limit end first: two equal limits race, and the driver words the failure its way.
    /// </summary>
    internal static string ConnectingWithin(string provider, string cs, TimeSpan limit)
    {
        var seconds = (int)Math.Clamp(Math.Ceiling(limit.TotalSeconds) + 1, 1, 600);
        switch (provider)
        {
            case "postgres":
                var postgres = new NpgsqlConnectionStringBuilder(cs);
                if (postgres.Timeout == 0 || postgres.Timeout > seconds) postgres.Timeout = seconds;
                return postgres.ConnectionString;
            case "mysql":
                var mysql = new MySqlConnectionStringBuilder(cs);
                if (mysql.ConnectionTimeout == 0 || mysql.ConnectionTimeout > seconds) mysql.ConnectionTimeout = (uint)seconds;
                return mysql.ConnectionString;
            case "sqlserver":
                var server = new SqlConnectionStringBuilder(cs);
                if (server.ConnectTimeout == 0 || server.ConnectTimeout > seconds) server.ConnectTimeout = seconds;
                return server.ConnectionString;
            default:
                return cs; // a file: there is nothing to wait for
        }
    }

    /// <param name="readsOnly">For a benchmark, which on SQL Server only runs what the plan shows to be a read.</param>
    /// <param name="changes">The statements of a SaveChanges on SQL Server, which may be several, all of them writes.</param>
    Task<ResultSet> Plan(string provider, string cs, string sql, List<QueryArg> args, CancellationToken ct,
        bool readsOnly = false, bool changes = false)
    {
        if (provider == "sqlserver") return SqlServerPlan(cs, Declarations(args) + sql, readsOnly, changes, ct);
        if (provider == "sqlite") cs = ReadOnlyIfThere(cs);
        // EXPLAIN never runs the statement. The transaction is a second lock, and SQLite is opened read-only instead.
        // MySQL refuses to explain a write in a read-only transaction, so for writes it is only rolled back.
        var writes = !sql.StartsWith("select", StringComparison.OrdinalIgnoreCase)
            && (!sql.StartsWith("with", StringComparison.OrdinalIgnoreCase) || UpdateOrDelete().IsMatch(sql));
        return OnConnection(provider, cs, PlanTimeout, async (conn, driver) =>
        {
            if (provider != "sqlite")
                await Exec(conn, provider == "postgres" ? "BEGIN READ ONLY" : writes ? "START TRANSACTION" : "START TRANSACTION READ ONLY", driver);
            try
            {
                ct.ThrowIfCancellationRequested();
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = (provider == "sqlite" ? "EXPLAIN QUERY PLAN " : "EXPLAIN ") + sql;
                cmd.CommandTimeout = 25;
                foreach (var arg in args) cmd.Parameters.Add(Parameter(cmd, arg));
                await using var reader = await cmd.ExecuteReaderAsync(driver);
                var columns = Enumerable.Range(0, reader.FieldCount).Select(i => new Col(reader.GetName(i), TypeName(reader, i))).ToList();
                var rows = new List<object?[]>();
                while (rows.Count < 500 && await reader.ReadAsync(driver))
                    rows.Add([.. Enumerable.Range(0, reader.FieldCount).Select(i => Cell(reader.IsDBNull(i) ? null : reader.GetValue(i)))]);
                return provider == "sqlite" ? Tree(rows) : new ResultSet(columns, rows, false, -1);
            }
            finally
            {
                if (provider != "sqlite") await Rollback(conn);
            }
        }, ct);
    }

    /// <summary>
    /// The statement to prefix with EXPLAIN, without its comments. What is checked here is exactly what runs: what
    /// follows EXPLAIN must be that keyword, or ANALYZE or PRAGMA could follow it and run. A second statement after it
    /// would simply run too, so there must be none.
    /// </summary>
    static string SingleQuery(string provider, string? sql)
    {
        var text = sql ?? "";
        RefuseCutShort(text);
        var statement = WithoutComments(provider, text).Trim().TrimEnd(';').TrimEnd();
        // Deliberately strict: a ';' inside a string is refused too. "/*!" is SQL that MySQL runs despite looking like a comment.
        if (statement.Contains(';') || text.Contains("/*!", StringComparison.Ordinal) || text.Contains("/*M!", StringComparison.Ordinal)
            || !Explainable().IsMatch(statement))
            throw new ApiException(400, NoSingleStatement);
        if (provider == "sqlserver") RefuseOtherServers(WithoutComments(provider, statement, codeOnly: true));
        return statement;
    }

    static void RefuseCutShort(string sql)
    {
        if (sql.TrimEnd().TrimEnd(';').TrimEnd().EndsWith('…')) throw new ApiException(400, "This query was too long to be captured whole.");
    }

    string ReadOnlySqlite(string project, string? file)
    {
        if (string.IsNullOrEmpty(file) || file.Contains('\0')) throw new ApiException(400, "This query did not run against a database file.");
        var full = RealPath(file);
        var comparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var inProject = full.StartsWith(RealPath(projects.Dir(project)) + Path.DirectorySeparatorChar, comparison);
        if (!inProject && !All().Any(c => c.Provider == "sqlite" && full.Equals(SqliteFile(c.ConnectionString), comparison)))
            throw new ApiException(400, "This database is not in the project or in the Databases panel.");
        if (!File.Exists(full)) throw new ApiException(404, "The database file no longer exists.");
        // No pooling: an idle handle would stop Windows from deleting or renaming the project.
        return new SqliteConnectionStringBuilder { DataSource = full, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ConnectionString;
    }

    /// <summary>
    /// A database file that exists is opened read-only, and with no pooling (see above). The console may be on one
    /// that does not exist yet: an empty database in memory stands in for it, so that explaining does not create it.
    /// </summary>
    static string ReadOnlyIfThere(string cs)
    {
        var builder = new SqliteConnectionStringBuilder(cs) { Pooling = false };
        if (File.Exists(builder.DataSource)) builder.Mode = SqliteOpenMode.ReadOnly;
        else if (builder.Mode == SqliteOpenMode.ReadWriteCreate && Path.IsPathFullyQualified(builder.DataSource)) builder.DataSource = ":memory:";
        return builder.ConnectionString;
    }

    static string? SqliteFile(string connectionString)
    {
        try { return RealPath(new SqliteConnectionStringBuilder(connectionString).DataSource); }
        catch (Exception e) when (e is ArgumentException or ApiException) { return null; } // broken: it matches nothing
    }

    /// <summary>The path with every link in it followed, so a link inside the project cannot lead the app elsewhere.</summary>
    static string RealPath(string path, int depth = 0)
    {
        if (depth > 16) throw new ApiException(400, "Too many links in the database path.");
        var full = Path.GetFullPath(path);
        var current = Path.GetPathRoot(full)!;
        foreach (var segment in full[current.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            string? link;
            try { link = new FileInfo(current).LinkTarget; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new ApiException(400, "The database path cannot be read."); }
            if (link is not null)
                current = RealPath(Path.GetFullPath(link, Path.GetDirectoryName(current)!), depth + 1);
        }
        return current;
    }

    /// <summary>The saved connection that points where the query ran. The program's own credentials never leave it.</summary>
    string SavedConnection(QueryTarget target) =>
        (target.Provider == "sqlserver" ? SavedSqlServer(target)
            : All().FirstOrDefault(c => c.Provider == target.Provider && Matches(c, target))?.ConnectionString)
        ?? throw new ApiException(400, "This query ran against a database that is not in the Databases panel. Add its connection there.");

    static bool Matches(ConnectionInfo connection, QueryTarget target)
    {
        try
        {
            var cs = new DbConnectionStringBuilder { ConnectionString = connection.ConnectionString };
            string Get(params string[] keys) => keys.Select(k => cs.TryGetValue(k, out var v) ? v?.ToString() : null).FirstOrDefault(v => !string.IsNullOrEmpty(v)) ?? "";
            var defaultPort = connection.Provider == "postgres" ? "5432" : "3306";
            string Port(string? p) => string.IsNullOrEmpty(p) ? defaultPort : p;
            using var probe = Create(connection.Provider, connection.ConnectionString); // never opened: it only reads the database name
            return Get("Host", "Server", "Data Source").Equals(target.Server, StringComparison.OrdinalIgnoreCase)
                && Port(Get("Port")) == Port(target.Port)
                && probe.Database == target.Database;
        }
        catch (ArgumentException) { return false; }
    }

    static async Task Exec(DbConnection conn, string sql, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync(ct);
    }

    static async Task Rollback(DbConnection conn)
    {
        // If the connection broke, the server rolls back by itself, and the first error is the one to report.
        try { await Exec(conn, "ROLLBACK", CancellationToken.None); }
        catch (Exception e) when (e is DbException or InvalidOperationException) { }
    }

    static DbParameter Parameter(DbCommand cmd, QueryArg arg)
    {
        var c = CultureInfo.InvariantCulture;
        var parameter = cmd.CreateParameter();
        parameter.ParameterName = arg.Name ?? "";
        if (arg.Value is not { } v)
        {
            if (Enum.TryParse<System.Data.DbType>(arg.DbType, out var type) && type is not System.Data.DbType.Object) parameter.DbType = type;
            parameter.Value = DBNull.Value;
            return parameter;
        }
        parameter.Value = arg.Type switch
        {
            "Boolean" => bool.Parse(v),
            "Byte" => byte.Parse(v, c),
            "SByte" => sbyte.Parse(v, c),
            "Int16" => short.Parse(v, c),
            "UInt16" => ushort.Parse(v, c),
            "Int32" => int.Parse(v, c),
            "UInt32" => uint.Parse(v, c),
            "Int64" => long.Parse(v, c),
            "UInt64" => ulong.Parse(v, c),
            "Single" => float.Parse(v, c),
            "Double" => double.Parse(v, c),
            "Decimal" => decimal.Parse(v, c),
            "Guid" => Guid.Parse(v),
            "DateTime" => DateTime.Parse(v, c, DateTimeStyles.RoundtripKind),
            "DateTimeOffset" => DateTimeOffset.Parse(v, c, DateTimeStyles.RoundtripKind),
            "DateOnly" => DateOnly.Parse(v, c),
            "TimeOnly" => TimeOnly.Parse(v, c),
            "TimeSpan" => TimeSpan.Parse(v, c),
            _ => v,
        };
        return parameter;
    }

    /// <summary>SQLite answers with (id, parent, notused, detail) rows; indent each under its parent.</summary>
    static ResultSet Tree(List<object?[]> rows)
    {
        var depth = new Dictionary<long, int> { [0] = -1 };
        var lines = rows.Select(r =>
        {
            var level = depth.GetValueOrDefault(Convert.ToInt64(r[1]), -1) + 1;
            depth[Convert.ToInt64(r[0])] = level;
            return new object?[] { new string(' ', level * 3) + r[3] };
        }).ToList();
        if (lines.Count == 0) lines.Add(["SQLite reports no steps for this statement."]);
        return new ResultSet([new Col("QUERY PLAN", "String")], lines, false, -1);
    }
}
