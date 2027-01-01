// Playground .NET Kit v1 — copied into every project and refreshed before each run. Do not edit.
// Zero dependencies: only the BCL, so it compiles on every SDK from .NET 8 up.
#nullable enable
#pragma warning disable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace Playground;

/// <summary>Measurements and helpers that feed the Metrics, Tables and Queries tabs.</summary>
public static class Pg
{
    internal const string Mark = "\u001ePG\u001f";
    static TextWriter? _out;
    static TextWriter Out => _out ??= Console.Out;
    static string _group = "";

    internal static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        IncludeFields = true,
        ReferenceHandler = ReferenceHandler.IgnoreCycles,
        MaxDepth = 16,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
    };

    // ───────────────────────────── events ─────────────────────────────

    internal static void Emit(string kind, object? data)
    {
        try
        {
            var json = JsonSerializer.Serialize(new { k = kind, d = data }, Json);
            lock (Out) Out.WriteLine(Mark + json);
        }
        catch { /* metrics must never break user code */ }
    }

    static void Say(string text) { lock (Out) Out.WriteLine(text); }

    /// <summary>Starts a named group. Benchmarks that follow are compared against each other in the Metrics tab.</summary>
    public static void Section(string title)
    {
        _group = title;
        Say($"── {title} ──");
        Emit("section", new { title });
    }

    // ───────────────────────────── benchmarks ─────────────────────────────

    public static BenchResult Bench(string name, Action action, int budgetMs = 800) => Run(name, action, budgetMs);

    public static BenchResult Bench<T>(string name, Func<T> func, int budgetMs = 800) =>
        Run(name, () => { Sink<T>.Value = func(); }, budgetMs);

    public static BenchResult BenchAsync(string name, Func<Task> func, int budgetMs = 800) =>
        Run(name, () => func().GetAwaiter().GetResult(), budgetMs);

    public static BenchResult BenchAsync<T>(string name, Func<Task<T>> func, int budgetMs = 800) =>
        Run(name, () => { Sink<T>.Value = func().GetAwaiter().GetResult(); }, budgetMs);

    static class Sink<T> { public static volatile object? Boxed; public static T? Value; }

    static double? _overheadNs;

    /// <summary>Cost of calling an empty delegate in a loop; subtracted so tiny operations are not dominated by the harness.</summary>
    static double Overhead()
    {
        if (_overheadNs is { } o) return o;
        Action empty = static () => { };
        for (var i = 0; i < 100_000; i++) empty();
        const int n = 5_000_000;
        var sw = Stopwatch.StartNew();
        for (var i = 0; i < n; i++) empty();
        sw.Stop();
        return (_overheadNs = sw.Elapsed.TotalMilliseconds * 1e6 / n).Value;
    }

    static volatile bool _benching;

    static BenchResult Run(string name, Action act, int budgetMs)
    {
        _benching = true; // thousands of identical SQL commands would drown the Queries tab; bench results carry the timing
        try { return RunCore(name, act, budgetMs); }
        finally { _benching = false; }
    }

    static BenchResult RunCore(string name, Action act, int budgetMs)
    {
        var sw = Stopwatch.StartNew();
        var calls = 0;
        // Warm-up: lets the tiered JIT promote the code (tier-0 → tier-1 / OSR) before anything is measured.
        do { act(); calls++; }
        while (!((calls >= 10 && sw.ElapsedMilliseconds >= 250) || sw.ElapsedMilliseconds >= 1500));

        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        var overhead = Overhead();

        // Calibrate how many operations fit in one ≥5 ms sample (keeps timer and scheduler noise negligible).
        long n = 1;
        while (n < (1L << 28))
        {
            var t = TimeOps(act, n);
            if (t >= 5.0) break;
            n = t <= 0.0001 ? n * 16 : Math.Max(n + 1, (long)(n * Math.Min(16.0, 6.0 / t)));
        }

        var perOp = new List<double>(256);
        long totalOps = 0;
        var a0 = GC.GetTotalAllocatedBytes(true);
        int g0 = GC.CollectionCount(0), g1 = GC.CollectionCount(1), g2 = GC.CollectionCount(2);
        var total = Stopwatch.StartNew();
        var slow = false;
        while (perOp.Count < 300)
        {
            var ms = TimeOps(act, n);
            totalOps += n;
            perOp.Add(Math.Max(0, ms * 1e6 / n - overhead));
            slow = ms / n > 50;
            var minSamples = slow ? 3 : 12;
            if (total.ElapsedMilliseconds >= budgetMs && perOp.Count >= minSamples) break;
            if (slow && total.ElapsedMilliseconds >= budgetMs * 4) break;
        }
        total.Stop();
        var alloc = (GC.GetTotalAllocatedBytes(true) - a0) / (double)totalOps;
        var d0 = GC.CollectionCount(0) - g0; var d1 = GC.CollectionCount(1) - g1; var d2 = GC.CollectionCount(2) - g2;

        perOp.Sort();
        var median = Percentile(perOp, 0.5);
        var p95 = Percentile(perOp, 0.95);

        // Mean and spread ignore Tukey outliers (a scheduler hiccup should not define the result); min/max/p95 keep everything.
        var q1 = Percentile(perOp, 0.25); var q3 = Percentile(perOp, 0.75); var iqr = q3 - q1;
        var inliers = perOp.Count >= 8 ? perOp.Where(x => x >= q1 - 1.5 * iqr && x <= q3 + 1.5 * iqr).ToList() : perOp;
        if (inliers.Count == 0) inliers = perOp;
        var mean = inliers.Average();
        var std = inliers.Count > 1 ? Math.Sqrt(inliers.Sum(x => (x - mean) * (x - mean)) / (inliers.Count - 1)) : 0;

        var r = new BenchResult(name, _group, totalOps, perOp.Count, mean, median, p95, perOp[0], perOp[^1], std,
            median > 0 ? 1e9 / median : double.PositiveInfinity, alloc, d0, d1, d2, perOp.Count - inliers.Count);
        Emit("bench", r);
        var cv = mean > 0 ? std / mean * 100 : 0;
        Say(FormattableString.Invariant($"  ▸ {name,-34} {Fmt(median),10}/op  ±{cv:0.#}%   {Rate(r.OpsPerSec)} ops/s   {Bytes(alloc)}/op   GC {d0}/{d1}/{d2}"));
        return r;
    }

    static double TimeOps(Action act, long n)
    {
        var start = Stopwatch.GetTimestamp();
        for (long i = 0; i < n; i++) act();
        return Stopwatch.GetElapsedTime(start).TotalMilliseconds;
    }

    static double Percentile(List<double> sorted, double p)
    {
        if (sorted.Count == 0) return 0;
        var idx = (int)Math.Ceiling(p * sorted.Count) - 1;
        return sorted[Math.Clamp(idx, 0, sorted.Count - 1)];
    }

    // ───────────────────────────── single-shot timing ─────────────────────────────

    /// <summary>Times one call, including JIT/cold-start cost. Use <see cref="Bench"/> for steady-state numbers.</summary>
    public static T Time<T>(string name, Func<T> func)
    {
        GC.Collect();
        var a0 = GC.GetTotalAllocatedBytes(true);
        int g0 = GC.CollectionCount(0), g1 = GC.CollectionCount(1), g2 = GC.CollectionCount(2);
        var sw = Stopwatch.StartNew();
        T result;
        try { result = func(); }
        finally
        {
            sw.Stop();
            var alloc = GC.GetTotalAllocatedBytes(true) - a0;
            var ms = sw.Elapsed.TotalMilliseconds;
            Emit("time", new { name, group = _group, ms, allocBytes = alloc,
                gc0 = GC.CollectionCount(0) - g0, gc1 = GC.CollectionCount(1) - g1, gc2 = GC.CollectionCount(2) - g2 });
            Say(FormattableString.Invariant($"  ⏱ {name,-34} {Fmt(ms * 1e6),10}   {Bytes(alloc)} allocated"));
        }
        return result;
    }

    public static void Time(string name, Action action) => Time<object?>(name, () => { action(); return null; });

    public static async Task<T> TimeAsync<T>(string name, Func<Task<T>> func)
    {
        GC.Collect();
        var a0 = GC.GetTotalAllocatedBytes(true);
        var sw = Stopwatch.StartNew();
        try { return await func(); }
        finally
        {
            sw.Stop();
            var ms = sw.Elapsed.TotalMilliseconds;
            Emit("time", new { name, group = _group, ms, allocBytes = GC.GetTotalAllocatedBytes(true) - a0, gc0 = 0, gc1 = 0, gc2 = 0 });
            Say(FormattableString.Invariant($"  ⏱ {name,-34} {Fmt(ms * 1e6),10}"));
        }
    }

    // ───────────────────────────── tables & dumps ─────────────────────────────

    public static void Table(IEnumerable? rows, string? title = null, int max = 200)
    {
        if (rows is null) { Dump<object?>(null, title); return; }
        var taken = new List<object?>();
        var total = 0;
        foreach (var item in rows) { total++; if (taken.Count < max) taken.Add(item); }

        var sample = taken.FirstOrDefault(x => x is not null);
        var columns = new List<string>();
        var getters = new List<Func<object, object?>>();
        if (sample is null || IsScalar(sample.GetType()))
        {
            columns.Add("value");
            getters.Add(o => o);
        }
        else if (sample is IDictionary<string, object?> dict)
        {
            foreach (var key in dict.Keys.Take(30)) { var k = key; columns.Add(k); getters.Add(o => ((IDictionary<string, object?>)o).TryGetValue(k, out var v) ? v : null); }
        }
        else
        {
            var t = sample.GetType();
            foreach (var p in t.GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.GetIndexParameters().Length == 0).Take(30))
            { columns.Add(p.Name); var pp = p; getters.Add(o => { try { return pp.GetValue(o); } catch { return null; } }); }
            foreach (var f in t.GetFields(BindingFlags.Public | BindingFlags.Instance).Take(Math.Max(0, 30 - columns.Count)))
            { columns.Add(f.Name); var ff = f; getters.Add(o => ff.GetValue(o)); }
        }

        var data = taken.Select(row => getters.Select(g => row is null ? null : Cell(g(row))).ToArray()).ToArray();
        Emit("table", new { title, columns, rows = data, total, shown = data.Length });
        Say($"  ▤ {title ?? "table"} · {total} row{(total == 1 ? "" : "s")} (see Tables)");
    }

    public static T Dump<T>(T value, string? label = null)
    {
        if (value is IEnumerable e && value is not string && value is not IDictionary)
        {
            Table(e, label);
            return value;
        }
        string json;
        try { json = JsonSerializer.Serialize(value, new JsonSerializerOptions(Json) { WriteIndented = true }); }
        catch (Exception ex) { json = JsonSerializer.Serialize(new { error = ex.Message }); }
        Emit("dump", new { label, type = value?.GetType().Name, json });
        Say($"  ◆ {(label is null ? "" : label + ": ")}{Shorten(json.Replace("\n", " "), 140)}");
        return value;
    }

    static bool IsScalar(Type t) => t.IsPrimitive || t.IsEnum || t == typeof(string) || t == typeof(decimal) || t == typeof(DateTime)
        || t == typeof(DateTimeOffset) || t == typeof(TimeSpan) || t == typeof(Guid) || t == typeof(DateOnly) || t == typeof(TimeOnly);

    static object? Cell(object? v) => v switch
    {
        null => null,
        string s => Shorten(s, 500),
        bool or byte or sbyte or short or ushort or int or uint or long or ulong => v,
        float f => double.IsFinite(f) ? f : f.ToString(),
        double d => double.IsFinite(d) ? d : d.ToString(),
        decimal m => m,
        DateTime dt => dt.ToString("yyyy-MM-dd HH:mm:ss"),
        DateTimeOffset dto => dto.ToString("yyyy-MM-dd HH:mm:ss zzz"),
        Enum en => en.ToString(),
        IEnumerable and not string => "[" + string.Join(", ", ((IEnumerable)v).Cast<object?>().Take(6).Select(x => x?.ToString())) + "]",
        _ => Shorten(v.ToString() ?? "", 500),
    };

    // ───────────────────────────── connections ─────────────────────────────

    /// <summary>Connection string of a database linked to this project (Databases panel). Throws a helpful error when missing.</summary>
    public static string Connection(string name = "default")
    {
        var v = Environment.GetEnvironmentVariable("PG_CONN_" + Norm(name));
        if (!string.IsNullOrEmpty(v)) return v;
        var needs = Environment.GetEnvironmentVariable("PG_DEFAULT_NEEDS");
        if (Norm(name) == "DEFAULT" && !string.IsNullOrEmpty(needs))
            throw new InvalidOperationException(
                $"No {needs} database is linked to this project. " +
                $"Open the Databases panel and turn on \"Use in this project\" for a {needs} database, or create one there.");
        var known = Environment.GetEnvironmentVariables().Keys.Cast<string>()
            .Where(k => k.StartsWith("PG_CONN_")).Select(k => k["PG_CONN_".Length..].ToLowerInvariant()).ToArray();
        throw new InvalidOperationException(
            $"No database named '{name}' is linked to this project. " +
            (known.Length > 0 ? $"Available: {string.Join(", ", known)}." : "Open the Databases panel and link one."));
    }

    public static string Provider(string name = "default") => Environment.GetEnvironmentVariable("PG_PROVIDER_" + Norm(name)) ?? "";

    /// <summary>Path of this project's private SQLite file (data.db in the project folder).</summary>
    public static string SqlitePath => Environment.GetEnvironmentVariable("PG_SQLITE") ?? Path.Combine(Directory.GetCurrentDirectory(), "data.db");

    public static string SqliteConnectionString => $"Data Source={SqlitePath}";

    static string Norm(string name) => new string(name.ToUpperInvariant().Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray());

    // ───────────────────────────── SQL tracing ─────────────────────────────

    public static void TraceSql(string text, double ms, string kind = "reader", int paramCount = 0, string? parameters = null, string? error = null)
    {
        if (_benching) return;
        Emit("sql", new { text = Shorten(text, 4000), ms, kind, paramCount, parameters, error });
    }

    // Besides what the Queries tab shows, reports where the command ran and its parameter values, so the app can
    // ask that database for the plan. Never the connection string: it may hold a password.
    internal static void TraceCommand(DbCommand command, double ms, string kind, string? error)
    {
        if (_benching) return;
        var ps = command.Parameters.Cast<DbParameter>().ToList();
        var shown = ps.Count > 0 ? string.Join(", ", ps.Take(8).Select(p => $"{p.ParameterName}={p.Value}")) : null;
        // The Queries tab asks for the plan of the first command of each group, so only the first with a given text
        // carries what that takes: a loop of a thousand inserts must not send a thousand copies of its values.
        var sql = command.CommandText;
        var target = FirstWith(sql) ? Target(command.Connection) : null;
        // A shortened text cannot be explained. SQL Server is only told the names and types of the parameters.
        var args = target is null || sql.Length > 4000 ? null : Args(ps, command.Connection?.GetType().Name == "SqlConnection");
        Emit("sql", new { text = Shorten(sql, 4000), ms, kind, paramCount = ps.Count, parameters = shown, error, target, args });
    }

    // Hashes, not the texts, and only the latest ones: this lives in the program being measured. A collision only
    // costs one Explain button; a text let go of and run again only carries its plan data once more.
    const int RememberedTexts = 1000;
    static readonly HashSet<int> _seen = [];
    static readonly Queue<int> _oldest = [];

    static bool FirstWith(string sql)
    {
        var hash = sql.GetHashCode();
        lock (_seen)
        {
            if (!_seen.Add(hash)) return false;
            _oldest.Enqueue(hash);
            if (_oldest.Count > RememberedTexts) _seen.Remove(_oldest.Dequeue());
            return true;
        }
    }

    static object? Target(DbConnection? connection)
    {
        try
        {
            var provider = connection?.GetType().Name switch { "SqliteConnection" => "sqlite", "NpgsqlConnection" => "postgres", "MySqlConnection" => "mysql", "SqlConnection" => "sqlserver", _ => null };
            if (provider is null) return null;
            // SQL Server names its port inside the server ("host,1433"), under any of several keys.
            if (provider == "sqlserver") return new { provider, server = connection!.DataSource, database = connection.Database };
            var cs = new DbConnectionStringBuilder { ConnectionString = connection!.ConnectionString };
            string Get(params string[] keys) => keys.Select(k => cs.TryGetValue(k, out var v) ? v?.ToString() : null).FirstOrDefault(v => !string.IsNullOrEmpty(v)) ?? "";
            if (provider != "sqlite") return new { provider, server = Get("Host", "Server", "Data Source"), port = Get("Port"), database = connection.Database };

            var source = Get("Data Source", "DataSource", "Filename");
            if (source.Length == 0 || source == ":memory:") return null;
            var file = Path.GetFullPath(source);
            // The working directory may be reported through a symlink (macOS /var): say it the way the app knows the project.
            var cwd = Directory.GetCurrentDirectory() + Path.DirectorySeparatorChar;
            if (Environment.GetEnvironmentVariable("PG_PROJECT_DIR") is { Length: > 0 } dir && file.StartsWith(cwd, StringComparison.Ordinal))
                file = Path.Combine(dir, file[cwd.Length..]);
            return new { provider, file };
        }
        catch { return null; } // a plan is a convenience: never fail the program's query over it
    }

    // Null when the values cannot be sent back exactly (binary data, arrays) or are too much to carry around.
    // Without values only their number is limited, to the most SQL Server takes: a SaveChanges sends hundreds.
    static List<object>? Args(List<DbParameter> parameters, bool typesOnly)
    {
        if (parameters.Count > (typesOnly ? 2100 : 100)) return null;
        var args = new List<object>(parameters.Count);
        var length = 0;
        foreach (var p in parameters)
        {
            var value = typesOnly ? null : p.Value is Enum e ? Convert.ChangeType(e, Enum.GetUnderlyingType(e.GetType())) : p.Value;
            string? text = null;
            switch (value)
            {
                case null or DBNull: break;
                case string s when s.Length <= 2000: text = s; break;
                case DateTime d: text = d.ToString("O"); break;
                case DateTimeOffset d: text = d.ToString("O"); break;
                case DateOnly d: text = d.ToString("O"); break;
                case TimeOnly t: text = t.ToString("O"); break;
                case bool or byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal or Guid or TimeSpan or char:
                    text = Convert.ToString(value, CultureInfo.InvariantCulture); break;
                default: return null;
            }
            if ((length += text?.Length ?? 0) > 8000) return null;
            // SqlClient throws from DbType for a value it cannot send (a uint): that command failed, and is still listed.
            try { args.Add(new { name = p.ParameterName, type = text is null ? null : value!.GetType().Name, dbType = p.DbType.ToString(), value = text }); }
            catch (ArgumentException) { return null; }
        }
        return args;
    }

    // ───────────────────────────── formatting ─────────────────────────────

    internal static string Fmt(double ns) => FormattableString.Invariant(ns switch
    {
        < 1_000 => $"{ns:0.##} ns",
        < 1_000_000 => $"{ns / 1_000:0.##} µs",
        < 1_000_000_000 => $"{ns / 1_000_000:0.##} ms",
        _ => $"{ns / 1_000_000_000:0.##} s",
    });

    static string Rate(double r) => FormattableString.Invariant(r switch
    {
        double.PositiveInfinity => $"∞",
        >= 1e9 => $"{r / 1e9:0.##}G",
        >= 1e6 => $"{r / 1e6:0.##}M",
        >= 1e3 => $"{r / 1e3:0.##}k",
        _ => $"{r:0.##}",
    });

    static string Bytes(double b) => FormattableString.Invariant(b switch
    {
        < 0.5 => $"0 B",
        < 1024 => $"{b:0.#} B",
        < 1024 * 1024 => $"{b / 1024:0.##} KB",
        < 1024L * 1024 * 1024 => $"{b / 1024 / 1024:0.##} MB",
        _ => $"{b / 1024 / 1024 / 1024:0.##} GB",
    });

    static string Shorten(string s, int max) => s.Length <= max ? s : s[..max] + "…";
}

public sealed record BenchResult(
    string Name, string Group, long Ops, int Samples,
    double MeanNs, double MedianNs, double P95Ns, double MinNs, double MaxNs, double StdDevNs,
    double OpsPerSec, double AllocBytesPerOp, int Gen0, int Gen1, int Gen2, int Outliers = 0);

/// <summary>LINQPad-style helpers: <c>query.Dump()</c> shows tables and objects in the Tables tab.</summary>
public static class PgExtensions
{
    public static T Dump<T>(this T value, string? label = null) => Pg.Dump(value, label);

    /// <summary>Times a deferred query by fully enumerating it once.</summary>
    public static List<T> Timed<T>(this IEnumerable<T> source, string name) => Pg.Time(name, () => source.ToList());
}

// ───────────────────────────── process-level metrics ─────────────────────────────

internal static class PgBoot
{
    static long _peak;
    static Timer? _sampler;

    [ModuleInitializer]
    internal static void Init()
    {
        try { Console.OutputEncoding = new UTF8Encoding(false); } catch { }
        try { Console.InputEncoding = new UTF8Encoding(false); } catch { }

        var asm = typeof(PgBoot).Assembly;
        var optimized = asm.GetCustomAttribute<DebuggableAttribute>()?.IsJITOptimizerDisabled != true;
        Pg.Emit("env", new
        {
            runtime = RuntimeInformation.FrameworkDescription,
            os = RuntimeInformation.OSDescription,
            arch = RuntimeInformation.ProcessArchitecture.ToString(),
            cores = Environment.ProcessorCount,
            optimized,
            serverGc = GCSettings.IsServerGC,
            latency = GCSettings.LatencyMode.ToString(),
        });

        // PeakWorkingSet64 is not reported on every OS, so track the peak ourselves (cheap, 100 ms).
        _peak = Environment.WorkingSet;
        _sampler = new Timer(_ => { var w = Environment.WorkingSet; if (w > _peak) _peak = w; }, null, 100, 100);

        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try
            {
                var p = Process.GetCurrentProcess();
                var peak = Math.Max(Math.Max(_peak, Environment.WorkingSet), p.PeakWorkingSet64);
                Pg.Emit("proc", new
                {
                    wallMs = (DateTime.Now - p.StartTime).TotalMilliseconds,
                    userMs = p.UserProcessorTime.TotalMilliseconds,
                    kernelMs = p.PrivilegedProcessorTime.TotalMilliseconds,
                    peakMb = peak / 1048576.0,
                    allocMb = GC.GetTotalAllocatedBytes(false) / 1048576.0,
                    heapMb = GC.GetTotalMemory(false) / 1048576.0,
                    gc0 = GC.CollectionCount(0),
                    gc1 = GC.CollectionCount(1),
                    gc2 = GC.CollectionCount(2),
                    pauseMs = GC.GetTotalPauseDuration().TotalMilliseconds,
                    jitMs = JitInfo.GetCompilationTime().TotalMilliseconds,
                    jitMethods = JitInfo.GetCompiledMethodCount(),
                    contention = Monitor.LockContentionCount,
                    threads = ThreadPool.ThreadCount,
                });
            }
            catch { }
        };
    }
}

// ───────────────────────────── ADO.NET profiling (Dapper, raw ADO.NET) ─────────────────────────────

public static class PgDb
{
    /// <summary>Wraps a connection so every command is timed and shown in the Queries tab.</summary>
    public static DbConnection Profile(this DbConnection connection) => connection is PgProfiledConnection ? connection : new PgProfiledConnection(connection);
}

internal sealed class PgProfiledConnection : DbConnection
{
    internal readonly DbConnection Inner;
    public PgProfiledConnection(DbConnection inner) => Inner = inner;

    [AllowNull] public override string ConnectionString { get => Inner.ConnectionString; set => Inner.ConnectionString = value; }
    public override string Database => Inner.Database;
    public override string DataSource => Inner.DataSource;
    public override string ServerVersion => Inner.ServerVersion;
    public override ConnectionState State => Inner.State;
    public override void ChangeDatabase(string databaseName) => Inner.ChangeDatabase(databaseName);
    public override void Close() => Inner.Close();
    public override void Open() => Inner.Open();
    public override Task OpenAsync(CancellationToken cancellationToken) => Inner.OpenAsync(cancellationToken);
    protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => Inner.BeginTransaction(isolationLevel);
    protected override DbCommand CreateDbCommand() => new PgProfiledCommand(Inner.CreateCommand(), this);
    protected override void Dispose(bool disposing) { if (disposing) Inner.Dispose(); base.Dispose(disposing); }
}

internal sealed class PgProfiledCommand : DbCommand
{
    readonly DbCommand _inner;
    DbConnection? _conn;
    public PgProfiledCommand(DbCommand inner, DbConnection conn) { _inner = inner; _conn = conn; }

    [AllowNull] public override string CommandText { get => _inner.CommandText; set => _inner.CommandText = value; }
    public override int CommandTimeout { get => _inner.CommandTimeout; set => _inner.CommandTimeout = value; }
    public override CommandType CommandType { get => _inner.CommandType; set => _inner.CommandType = value; }
    public override bool DesignTimeVisible { get => _inner.DesignTimeVisible; set => _inner.DesignTimeVisible = value; }
    public override UpdateRowSource UpdatedRowSource { get => _inner.UpdatedRowSource; set => _inner.UpdatedRowSource = value; }
    protected override DbConnection? DbConnection
    {
        get => _conn;
        set { _conn = value; _inner.Connection = (value as PgProfiledConnection)?.Inner ?? value; }
    }
    protected override DbParameterCollection DbParameterCollection => _inner.Parameters;
    protected override DbTransaction? DbTransaction { get => _inner.Transaction; set => _inner.Transaction = value; }
    public override void Cancel() => _inner.Cancel();
    public override void Prepare() => _inner.Prepare();
    protected override DbParameter CreateDbParameter() => _inner.CreateParameter();

    public override int ExecuteNonQuery() => Trace("nonquery", () => _inner.ExecuteNonQuery());
    public override object? ExecuteScalar() => Trace("scalar", () => _inner.ExecuteScalar());
    protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) => Trace("reader", () => _inner.ExecuteReader(behavior));
    public override Task<int> ExecuteNonQueryAsync(CancellationToken ct) => TraceAsync("nonquery", () => _inner.ExecuteNonQueryAsync(ct));
    public override Task<object?> ExecuteScalarAsync(CancellationToken ct) => TraceAsync("scalar", () => _inner.ExecuteScalarAsync(ct));
    protected override async Task<DbDataReader> ExecuteDbDataReaderAsync(CommandBehavior behavior, CancellationToken ct) =>
        await TraceAsync("reader", () => _inner.ExecuteReaderAsync(behavior, ct));

    T Trace<T>(string kind, Func<T> run)
    {
        var sw = Stopwatch.StartNew();
        string? error = null;
        try { return run(); }
        catch (Exception ex) { error = ex.Message; throw; }
        finally { Report(kind, sw.Elapsed.TotalMilliseconds, error); }
    }

    async Task<T> TraceAsync<T>(string kind, Func<Task<T>> run)
    {
        var sw = Stopwatch.StartNew();
        string? error = null;
        try { return await run(); }
        catch (Exception ex) { error = ex.Message; throw; }
        finally { Report(kind, sw.Elapsed.TotalMilliseconds, error); }
    }

    void Report(string kind, double ms, string? error) => Pg.TraceCommand(_inner, ms, kind, error);

    protected override void Dispose(bool disposing) { if (disposing) _inner.Dispose(); base.Dispose(disposing); }
}
