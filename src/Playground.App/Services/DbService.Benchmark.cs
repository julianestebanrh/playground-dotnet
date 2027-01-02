using System.Data.Common;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Playground.App.Core;

namespace Playground.App.Services;

/// <summary>With no runs, the figures are those of the first run; with none of those either, it was not measured.</summary>
public sealed record BenchmarkQuery(string Sql, int? Rows, int Runs, double? MinMs, double? MedianMs, double? P95Ms, List<string> Warnings, string Plan);
public sealed record BenchmarkResult(List<BenchmarkQuery> Queries, double Ms, bool TimedOut, string? Notice = null);

/// <summary>Times the SELECTs of the SQL console. A benchmark repeats them many times, so nothing but reading is allowed.</summary>
public sealed partial class DbService
{
    const int MaxBenchmarked = 5;
    const int MaxRuns = 50;

    /// <summary>How long the timed runs last, all the queries together. Each is timed at least once.</summary>
    public TimeSpan BenchmarkTime { get; set; } = TimeSpan.FromSeconds(3);

    // What a WITH can lead besides a SELECT. replace() is also a function: REPLACE INTO is caught by INTO.
    [GeneratedRegex(@"\b(?:insert|update|delete)\b", RegexOptions.IgnoreCase)]
    private static partial Regex WriteKeyword();

    // INTO writes a table or, in MySQL even inside a read-only transaction, a file. The word alone is refused,
    // so that nothing written between it and what follows can hide it. It may touch what precedes it, as after \N (NULL).
    [GeneratedRegex(@"(?:(?<![a-z_])|(?<=\\N))into(?![a-z_])", RegexOptions.IgnoreCase)]
    private static partial Regex Into();

    [GeneratedRegex(@"\A(?:select|with)\b", RegexOptions.IgnoreCase)]
    private static partial Regex ReadKeyword();

    // What can make a database run what WithoutComments takes for a string or a quoted name.
    // PostgreSQL reads quotes otherwise after a backslash (standard_conforming_strings off, or an E'...' continued on
    // the next line), a "`" of an operator, or a "$$" that follows a character which is part of a name there. dblink and
    // pg_background run a string where the read-only transaction does not reach; U&"..." can spell their names, and so
    // can the string that query_to_xml and the functions after it run.
    [GeneratedRegex(@"\\|`|[^\x00-\x7F]\$|dblink|pg_background|u&""|(?<![a-z0-9_])(?:query_to_xml|ts_stat|ts_rewrite|crosstab|connectby|xpath_table)",
        RegexOptions.IgnoreCase)]
    private static partial Regex PostgresUnsure();

    // MySQL and MariaDB: a backslash (NO_BACKSLASH_ESCAPES), and a DEL, which after "--" starts a comment there.
    [GeneratedRegex(@"\\|\x7F")]
    private static partial Regex MySqlUnsure();

    // Outside the quotes: "$" may start a string (PostgreSQL, MySQL), "[" a name and q' a string of Oracle's kind
    // (MariaDB), and a SQLite variable such as $a(') takes a quote as part of its name.
    [GeneratedRegex(@"\$")]
    private static partial Regex PostgresUnsureCode();

    [GeneratedRegex(@"[$\[]|\bn?q\?", RegexOptions.IgnoreCase)]
    private static partial Regex MySqlUnsureCode();

    [GeneratedRegex(@"[$@:#]")]
    private static partial Regex SqliteUnsureCode();

    // A tag is a name, which may be written with letters of any alphabet.
    [GeneratedRegex(@"\G\$(?:(?:[a-z_]|[^\x00-\x7F])(?:\w|[^\x00-\x7F])*)?\$", RegexOptions.IgnoreCase)]
    private static partial Regex DollarQuote();

    /// <summary>For connecting, plans, warm-up and timed runs together.</summary>
    public TimeSpan BenchmarkLimit { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// What the driver gives one statement. Under the benchmark's own limit, so that a driver that knows why it gave up
    /// says so: a SQLite file that stays locked, a MySQL command timeout. It does not end a running SQLite statement; Timed does.
    /// </summary>
    public TimeSpan BenchmarkStatementTimeout { get; set; } = TimeSpan.FromSeconds(55);

    /// <summary>For tests: runs when the query at this position is about to have its first run.</summary>
    internal Action<int>? BeforeFirstRun;

    public async Task<BenchmarkResult> BenchmarkAsync(string id, string? sql, CancellationToken ct)
    {
        var (provider, cs) = Resolve(id);
        var queries = Selects(provider, sql);
        // Read-only whatever the connection string says, which also means a missing file is not created.
        if (provider == "sqlite") cs = new SqliteConnectionStringBuilder(cs) { Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ConnectionString;
        var measured = new Measured(queries);
        var timedOut = false;
        string? notice = null;
        var sw = Stopwatch.StartNew();
        try
        {
            await Within(provider, cs, BenchmarkLimit, "Benchmark", async (bounded, token) =>
            {
                await Measure(provider, bounded, measured, token);
                return true;
            }, ct);
        }
        // Out of time, by the benchmark's limit or the driver's: what was measured is still worth showing.
        catch (ApiException e) when (e.Message is TooSlow or Unended && measured.Any)
        {
            (timedOut, notice) = (true, e.Message == Unended ? MayStillRun : null);
        }
        return new BenchmarkResult(measured.Report(provider), sw.Elapsed.TotalMilliseconds, timedOut, notice);
    }

    const string OnlyReads = "Benchmark only runs SELECT queries: repeating anything else could change your data. "
        + "Each ';' starts a new query, and the word INTO is refused, even inside a string.";

    /// <summary>
    /// The queries in the text, without their comments and split at every ';'. What is checked here is exactly what
    /// runs: with no ';' left in a piece, no database can find a second statement in it.
    /// </summary>
    internal static List<string> Selects(string provider, string? sql)
    {
        sql ??= "";
        // SQL that MySQL and MariaDB run although it looks like a comment.
        if (sql.Contains("/*!", StringComparison.Ordinal) || sql.Contains("/*M!", StringComparison.Ordinal)) throw new ApiException(400, OnlyReads);
        var queries = new List<string>();
        foreach (var piece in WithoutComments(provider, sql).Split(';'))
        {
            var statement = piece.Trim();
            if (statement.Length == 0) continue;
            if (!ReadKeyword().IsMatch(statement) || Into().IsMatch(statement)) throw new ApiException(400, OnlyReads);
            // Only a WITH can lead a write (INTO apart), so a SELECT may say "update" or "delete", as a column or a string.
            if (statement.StartsWith("with", StringComparison.OrdinalIgnoreCase) && WritingWith(provider, statement) is { } writes)
                throw new ApiException(400, writes);
            // SQL Server needs no ';' between statements, so its queries are read word by word too.
            if (provider == "sqlserver" && WritingRefusal(statement) is { } why) throw new ApiException(400, why);
            queries.Add(statement);
        }
        if (queries.Count == 0) throw new ApiException(400, "Write or select at least one SELECT to benchmark.");
        if (queries.Count > MaxBenchmarked) throw new ApiException(400, $"Compare at most {MaxBenchmarked} queries at a time.");
        return queries;
    }

    /// <summary>
    /// Why this WITH is not run, or null when it only reads: a write word may only be inside a string or a quoted name,
    /// and then nothing may leave a doubt about where those end.
    /// </summary>
    static string? WritingWith(string provider, string statement)
    {
        if (WriteKeyword().Match(statement) is not { Success: true } said) return null;
        var code = WithoutComments(provider, statement, codeOnly: true);
        if (WriteKeyword().Match(code) is { Success: true } written)
            return $"Benchmark only runs SELECT queries, and this WITH could write: \"{written.Value}\" is there outside strings and quoted names.";

        // SQL Server has one way to read its quotes, and its queries are checked again word by word and by their plan.
        var doubt = provider switch
        {
            "postgres" => First(PostgresUnsure().Match(statement), PostgresUnsureCode().Match(code)),
            "mysql" => First(MySqlUnsure().Match(statement), MySqlUnsureCode().Match(code)),
            "sqlite" => First(SqliteUnsureCode().Match(code)),
            _ => null,
        };
        return doubt is null ? null
            : $"Benchmark only runs SELECT queries, and cannot tell that this WITH only reads: it says \"{said.Value}\" in quotes, "
                // In the code a "?" stands for what was quoted.
                + $"and with \"{doubt.Replace('?', '\'')}\" in the query the database could run it as code.";

        static string? First(params Match[] matches) => matches.FirstOrDefault(m => m.Success)?.Value;
    }

    /// <summary>
    /// Each comment as a blank, but for an optimizer hint inside a statement, which changes the plan; read the way the
    /// database reads it. Strings and quoted names are kept whole, unless only the code is asked for: then each is a
    /// "?", which still stands where something was written, and hints are blanks too.
    /// </summary>
    internal static string WithoutComments(string provider, string sql, bool codeOnly = false)
    {
        var mysql = provider == "mysql";
        var text = new StringBuilder(sql.Length);
        var i = 0;
        while (i < sql.Length)
        {
            var c = sql[i];
            var next = i + 1 < sql.Length ? sql[i + 1] : '\0';
            var end = i + 1;
            var comment = false;
            var quoted = false;
            if (c is '\'' or '"' or '`' || (c == '[' && provider is "sqlite" or "sqlserver"))
            {
                var close = c == '[' ? ']' : c;
                // PostgreSQL only escapes with a backslash in E'...'.
                var escapes = mysql ? c != '`' : provider == "postgres" && c == '\'' && i > 0 && sql[i - 1] is 'E' or 'e'
                    && (i < 2 || !(char.IsLetterOrDigit(sql[i - 2]) || sql[i - 2] == '_'));
                // In an E'...' a doubled quote does not end it: what follows is still read with escapes.
                var doubles = escapes && !mysql || c == '[' && provider == "sqlserver";
                while (end < sql.Length && (sql[end] != close || (doubles && end + 1 < sql.Length && sql[end + 1] == close)))
                    end += escapes && sql[end] == '\\' || sql[end] == close ? 2 : 1;
                end++;
                quoted = true;
            }
            // Right after a name, "$" is part of it.
            else if (c == '$' && provider == "postgres" && !(codeOnly && i > 0 && (char.IsLetterOrDigit(sql[i - 1]) || sql[i - 1] is '_' or '$'))
                && DollarQuote().Match(sql, i) is { Success: true } quote)
            {
                quoted = true;
                var close = sql.IndexOf(quote.Value, i + quote.Length, StringComparison.Ordinal);
                end = close < 0 ? sql.Length : close + quote.Length;
            }
            else if ((c == '-' && next == '-' && (!mysql || i + 2 >= sql.Length || sql[i + 2] <= ' ')) || (mysql && c == '#'))
            {
                // On SQL Server a carriage return alone ends a comment.
                var line = codeOnly || provider == "sqlserver" ? sql.AsSpan(i).IndexOfAny('\n', '\r') is var at and >= 0 ? i + at : -1 : sql.IndexOf('\n', i);
                (end, comment) = (line < 0 ? sql.Length : line, true);
            }
            else if (c == '/' && next == '*')
            {
                // PostgreSQL and SQL Server nest block comments; the others end at the first "*/".
                var depth = 1;
                end = i + 2;
                while (end < sql.Length && depth > 0)
                {
                    var two = sql.AsSpan(end, Math.Min(2, sql.Length - end));
                    if (two is "*/") { depth--; end += 2; }
                    else if (two is "/*" && provider is "postgres" or "sqlserver") { depth++; end += 2; }
                    else end++;
                }
                comment = codeOnly || !IsHint(text, sql.AsSpan(i, Math.Min(end, sql.Length) - i));
            }
            end = Math.Min(end, sql.Length);
            if (comment) text.Append(' ');
            else if (quoted && codeOnly) text.Append('?');
            else text.Append(sql, i, end - i);
            i = end;
        }
        return text.ToString();
    }

    /// <summary>
    /// A hint follows something of its own statement, and holds no ';' that would split it into what runs.
    /// </summary>
    static bool IsHint(StringBuilder before, ReadOnlySpan<char> comment)
    {
        if (!comment.StartsWith("/*+") || comment.Contains(';')) return false;
        for (var i = before.Length - 1; i >= 0 && before[i] != ';'; i--)
            if (!char.IsWhiteSpace(before[i])) return true;
        return false;
    }

    async Task Measure(string provider, string cs, Measured measured, CancellationToken ct)
    {
        var queries = measured.Queries;
        // Plans first: a query the database rejects is refused before anything is timed.
        for (var i = 0; i < queries.Count; i++) measured.Planned(i, await Plan(provider, cs, queries[i], [], ct, readsOnly: true));

        await OnConnection(provider, cs, BenchmarkLimit, async (conn, driver) =>
        {
            // SQL Server has no read-only one: what runs there has been checked, and is rolled back all the same.
            if (provider != "sqlite")
                await Exec(conn, provider switch
                {
                    "postgres" => "BEGIN READ ONLY",
                    "sqlserver" => "BEGIN TRANSACTION",
                    _ => "START TRANSACTION READ ONLY",
                }, driver);
            try
            {
                // A first run of each only fills the database's caches. The timed ones take turns, starting with a
                // different query each round, so that none has the better moment to itself.
                for (var i = 0; i < queries.Count; i++)
                {
                    BeforeFirstRun?.Invoke(i);
                    measured.FirstRun(i, await Timed(conn, queries[i], driver, ct));
                }
                var watch = Stopwatch.StartNew();
                for (var round = 0; round < MaxRuns && (round == 0 || watch.Elapsed < BenchmarkTime); round++)
                    for (var n = 0; n < queries.Count; n++)
                    {
                        var i = (round + n) % queries.Count;
                        measured.TimedRun(i, (await Timed(conn, queries[i], driver, ct)).Ms);
                    }
                return true;
            }
            finally
            {
                if (provider != "sqlite") await Rollback(conn);
            }
        }, ct);
    }

    /// <summary>What has been measured so far. The limit gives up on work that may still be adding to it, hence the lock.</summary>
    sealed class Measured(List<string> queries)
    {
        readonly Lock gate = new();
        readonly ResultSet?[] plans = new ResultSet?[queries.Count];
        readonly (int Rows, double Ms)?[] first = new (int, double)?[queries.Count];
        readonly List<double>[] times = [.. queries.Select(_ => new List<double>())];

        public List<string> Queries => queries;
        public bool Any { get { lock (gate) return first.Any(run => run is not null); } }
        public void Planned(int i, ResultSet plan) { lock (gate) plans[i] = plan; }
        public void FirstRun(int i, (int Rows, double Ms) run) { lock (gate) first[i] = run; }
        public void TimedRun(int i, double ms) { lock (gate) times[i].Add(ms); }

        /// <summary>Every query has its plan by the time one has run.</summary>
        public List<BenchmarkQuery> Report(string provider)
        {
            lock (gate)
                return [.. queries.Select((query, i) =>
                {
                    // With no timed run, the first one is all there is to show.
                    List<double> figures = times[i].Count > 0 ? [.. times[i].Order()] : first[i] is { } only ? [only.Ms] : [];
                    var none = figures.Count == 0;
                    return new BenchmarkQuery(query, first[i]?.Rows, times[i].Count,
                        none ? null : figures[0],
                        none ? null : (figures[(figures.Count - 1) / 2] + figures[figures.Count / 2]) / 2,
                        none ? null : figures[(int)Math.Ceiling(figures.Count * 0.95) - 1],
                        PlanWarnings(provider, plans[i]!), string.Join("\n", plans[i]!.Rows.Select(r => string.Join("  ", r))));
                })];
        }
    }

    // The driver's token is not the one that stops the benchmark, which is asked before each run.
    async Task<(int Rows, double Ms)> Timed(DbConnection conn, string sql, CancellationToken driver, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        StopWhenCancelled(conn, ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.CommandTimeout = (int)Math.Ceiling(BenchmarkStatementTimeout.TotalSeconds);
        var rows = 0;
        var watch = Stopwatch.StartNew();
        try
        {
            await using var reader = await cmd.ExecuteReaderAsync(driver);
            // Every value is read: a query that brings more than it needs has to pay for it.
            var values = new object[reader.FieldCount];
            var read = Reading(reader, values);
            while (await reader.ReadAsync(driver)) { read(); rows++; }
        }
        // The stop above can surface before the limit's own wait does: it is the limit all the same.
        catch (SqliteException) when (ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }
        return (rows, watch.Elapsed.TotalMilliseconds);
    }

    /// <summary>
    /// Reads the row the reader is on into <paramref name="values"/>. SqlClient cannot make a value of a CLR type
    /// (hierarchyid, geometry) without its assembly, nor a .NET decimal of a long one: its own types can.
    /// </summary>
    static Action Reading(DbDataReader reader, object[] values)
    {
        if (reader is not SqlDataReader server) return () => reader.GetValues(values);
        // A CLR type is the one named with its database and schema.
        var clr = Enumerable.Range(0, values.Length).Select(i => server.GetDataTypeName(i).Contains('.')).ToArray();
        return () =>
        {
            for (var i = 0; i < values.Length; i++) values[i] = clr[i] ? server.GetSqlBytes(i) : server.GetSqlValue(i);
        };
    }
}
