using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Data.Common;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Channels;
using Playground.App.Core;
using Playground.App.Services;
using Xunit;

namespace Playground.Tests;

/// <summary>Against a real server: nothing later in a console script runs after a failure or a stop.</summary>
[Collection("dotnet root")] // with ExplainTests: each rewrites the saved connections, which are one file
public sealed class ConsoleStopTests : IAsyncLifetime
{
    readonly DbService db = new(new ProjectService(new SdkService(), new NuGetService()));
    readonly string t = "stop_" + Guid.NewGuid().ToString("N")[..8];
    readonly List<(string Provider, string Id)> saved = [];

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var (_, id) in saved)
        {
            await Run(id, $"drop table {t}");
            db.Remove(id);
        }
    }

    /// <summary>A connection to the server, with a table of the rows 1, 2 and 3.</summary>
    async Task<string> Server(string provider)
    {
        var id = db.Add(t, provider, Environment.GetEnvironmentVariable(Variable(provider))!).Id;
        saved.Add((provider, id));
        Assert.Null((await Run(id, $"create table {t}(id int primary key)")).Error);
        Assert.Null((await Run(id, $"insert into {t} values (1), (2), (3)")).Error);
        return id;
    }

    static string Variable(string provider) => provider switch
    {
        "postgres" => "PG_TEST_POSTGRES",
        "mysql" => "PG_TEST_MYSQL",
        _ => "PG_TEST_SQLSERVER",
    };

    Task<QueryResult> Run(string id, string sql, CancellationToken ct = default) =>
        db.QueryAsync(id, sql, 500, ct).WaitAsync(TimeSpan.FromSeconds(30));

    async Task<long> Rows(string id)
    {
        var result = await Run(id, $"select count(*) from {t}");
        Assert.Null(result.Error);
        return Convert.ToInt64(result.Sets[0].Rows[0][0]);
    }

    // ── PostgreSQL's "copy" to the client ──

    // Refused before connecting, so no server is needed: any other script gets as far as failing to connect.
    [Theory]
    [InlineData("copy t to stdout; delete from t", true)]
    [InlineData("select 1;\n  COPY public.\"a;b\" (id) TO STDOUT (format csv); delete from t", true)]
    [InlineData("copy (select ';' from t) to /* here */ stdin", true)]
    [InlineData("/* a /* b */ c */ copy t to stdout; delete from t", true)]
    [InlineData("/* /* old */ */ copy t to stdout; delete from t", true)]
    [InlineData("select $é$ ' $é$; copy t to stdout; delete from t --'", true)]
    [InlineData("-- copy t to stdout\ndelete from t", false)]
    [InlineData("select 'x; copy t to stdout'; delete from t", false)]
    [InlineData("select E'it\\'s; copy t to stdout'", false)]
    [InlineData("do $body$ begin; copy t to stdout; end $body$", false)]
    [InlineData("copy t to '/tmp/t.csv'; delete from t", false)]
    public async Task A_script_that_copies_to_the_client_is_refused_whole(string sql, bool refused)
    {
        var id = db.Add(t, "postgres", "Host=127.0.0.1;Port=1;Username=nobody;Timeout=2").Id;
        try
        {
            var result = await Run(id, sql);

            Assert.Equal(refused, result.Error == "COPY to STDOUT is not supported in the SQL console, so nothing in the script ran.");
        }
        finally { db.Remove(id); }
    }

    [ServerFact("PG_TEST_POSTGRES")]
    public Task PostgreSql_runs_nothing_of_a_script_that_copies_to_the_client() =>
        StopsAt("postgres", "delete from {t} where id = 1; copy {t} to stdout; delete from {t}", "COPY to STDOUT");

    // ── A value the console cannot turn into a .NET one is not a failure of its statement ──

    // The server has run the whole script before the value is read, so nothing could be held back.
    async Task Shows(string provider, string select, string shown)
    {
        var id = await Server(provider);

        var result = await Run(id, $"{select}; delete from {t}");

        Assert.Null(result.Error);
        var values = result.Sets.Last(s => s.Columns.Count > 0).Rows[0];
        Assert.Equal(shown, string.Join(" | ", values.Select(v => v?.ToString() ?? "NULL")));
        Assert.Equal(0, await Rows(id));
    }

    [ServerTheory("PG_TEST_POSTGRES")]
    [InlineData("select interval '1 year 2 mons 3 days 04:05:06.5', 7", "14 mons 3 days 04:05:06.5000000 | 7")]
    [InlineData("select 1e40::numeric", "10000000000000000000000000000000000000000")]
    [InlineData("select 'NaN'::numeric, 7", "(unreadable numeric value) | 7")]
    [InlineData("select array['NaN'::numeric]", "(unreadable numeric[] value)")]
    [InlineData("select '10000-01-01'::date", "(unreadable date value)")]
    [InlineData("select 'infinity'::interval", "(unreadable interval value)")]
    [InlineData("select interval '1 mon 300000000 hours'", "(unreadable interval value)")]
    public Task PostgreSql_shows_what_it_can_of_a_value(string select, string shown) => Shows("postgres", select, shown);

    [ServerTheory("PG_TEST_MYSQL")]
    [InlineData("select cast(repeat('9', 65) as decimal(65,0))", "99999999999999999999999999999999999999999999999999999999999999999")]
    [InlineData("set sql_mode = ''; create temporary table z(d date); insert into z values ('0000-00-00'); select d, 7 from z", "(unreadable DATE value) | 7")]
    public Task MySql_shows_what_it_can_of_a_value(string select, string shown) => Shows("mysql", select, shown);

    [ServerTheory("PG_TEST_SQLSERVER")]
    [InlineData("select cast('99999999999999999999999999999999999999' as decimal(38,0)), 7", "99999999999999999999999999999999999999 | 7")]
    [InlineData("select cast('/1/2/' as hierarchyid), cast(null as hierarchyid)", "0x5B40 | NULL")]
    [InlineData("select geometry::Point(1, 2, 0)", "0x00000000010C000000000000F03F0000000000000040")]
    public Task SqlServer_shows_what_it_can_of_a_value(string select, string shown) => Shows("sqlserver", select, shown);

    // ── A statement that fails ──

    const string Duplicate = "insert into {t} values (1)";
    const string EightResults = "select 1; select 2; select 3; select 4; select 5; select 6; select 7; select 8; ";

    async Task StopsAt(string provider, string script, string error, long left = 3)
    {
        var id = await Server(provider);

        var result = await Run(id, script.Replace("{t}", t));

        Assert.NotNull(result.Error);
        Assert.Contains(error, result.Error);
        Assert.Equal(left, await Rows(id));
    }

    [ServerTheory("PG_TEST_POSTGRES")]
    [InlineData($"{Duplicate}; delete from {{t}}", "duplicate key")]
    [InlineData("select 1/(id-2) from {t} order by id; delete from {t}", "division by zero")]
    [InlineData($"begin; delete from {{t}}; {Duplicate}; {Duplicate}; commit", "duplicate key")]
    public Task PostgreSql_stops_at_a_failing_statement(string script, string error) => StopsAt("postgres", script, error);

    [ServerTheory("PG_TEST_MYSQL")]
    [InlineData($"{Duplicate}; delete from {{t}}", "Duplicate entry")]
    [InlineData($"{EightResults}{Duplicate}; delete from {{t}}", "Duplicate entry")]
    [InlineData($"begin; delete from {{t}} where id > 1; {Duplicate}; commit", "Duplicate entry")]
    public Task MySql_stops_at_a_failing_statement(string script, string error) => StopsAt("mysql", script, error);

    [ServerTheory("PG_TEST_SQLSERVER")]
    [InlineData($"{Duplicate}; delete from {{t}}", "duplicate key")]
    [InlineData($"select 1; {Duplicate}; delete from {{t}}", "duplicate key")]
    [InlineData($"{EightResults}{Duplicate}; delete from {{t}}", "duplicate key")]
    [InlineData("select 1/(id-2) from {t}; delete from {t}", "Divide by zero")]
    [InlineData("raiserror('boom', 16, 1); delete from {t}", "boom")]
    [InlineData("select 1; raiserror('boom', 11, 1); delete from {t}", "boom")]
    [InlineData($"begin tran; delete from {{t}} where id > 1; {Duplicate}; commit", "duplicate key")]
    [InlineData("begin tran; delete from {t}; raiserror('boom', 16, 1); commit", "boom")]
    [InlineData("exec('raiserror(''boom'', 16, 1)'); delete from {t}", "boom")]
    [InlineData("exec sp_executesql N'begin tran'; delete from {t}", "Transaction count")]
    public Task SqlServer_stops_at_a_failing_statement(string script, string error) => StopsAt("sqlserver", script, error);

    // Both lines say why; the second alone says nothing.
    [ServerFact("PG_TEST_SQLSERVER")]
    public async Task SqlServer_keeps_every_message_of_a_statement_that_fails()
    {
        var id = await Server("sqlserver");
        await Run(id, $"alter table {t} add v int constraint {t}_df default 0");

        var result = await Run(id, $"alter table {t} drop column v; delete from {t}");

        Assert.Contains("is dependent on column", result.Error);
        Assert.Contains("ALTER TABLE DROP COLUMN v failed", result.Error);
        Assert.Equal(3, await Rows(id));
    }

    [ServerFact("PG_TEST_SQLSERVER")]
    public async Task SqlServer_keeps_what_ran_before_a_statement_that_fails_and_holds_no_lock()
    {
        var id = await Server("sqlserver");

        var result = await Run(id, $"delete from {t} where id = 1; begin tran; delete from {t}; raiserror('boom', 16, 1); commit");

        Assert.Equal("boom", result.Error);
        // Asked by a connection of its own, which would wait for a transaction left open on the console's.
        await using var other = new Microsoft.Data.SqlClient.SqlConnection(Environment.GetEnvironmentVariable("PG_TEST_SQLSERVER") + ";Application Name=other");
        await other.OpenAsync();
        await using var count = other.CreateCommand();
        count.CommandText = $"set lock_timeout 2000; select count(*) from {t}";
        Assert.Equal(2, await count.ExecuteScalarAsync());
    }

    // A procedure without a "try" of its own stops at its first error too.
    [ServerFact("PG_TEST_SQLSERVER")]
    public async Task SqlServer_stops_a_procedure_at_its_failing_statement()
    {
        var id = await Server("sqlserver");
        Assert.Null((await Run(id, $"create procedure {t}_p as insert into {t} values (1); delete from {t}")).Error);
        try
        {
            Assert.Contains("duplicate key", (await Run(id, $"exec {t}_p")).Error);
            Assert.Equal(3, await Rows(id));
        }
        finally { await Run(id, $"drop procedure {t}_p"); }
    }

    // ── What works today goes on working ──

    [ServerTheory("PG_TEST_SQLSERVER")]
    // A procedure called without "exec" must be the first thing in its batch.
    [InlineData("sp_executesql N'delete from {t} where id = 3'", 2)]
    [InlineData("create view {t}_v as select id from {t}", 3)]
    [InlineData("begin try insert into {t} values (1) end try begin catch delete from {t} where id = 3 end catch", 2)]
    [InlineData("raiserror('note', 10, 1); delete from {t} where id = 3", 2)]
    [InlineData("delete from {t} where id = 3 -- the last one", 2)]
    [InlineData("  -- nothing to run", 3)]
    // Never committed: what it did is rolled back when the console lets go of the connection.
    [InlineData("begin tran; delete from {t}", 3)]
    [InlineData("set implicit_transactions on; delete from {t}", 3)]
    [InlineData("begin tran; delete from {t} -- execute later", 3)]
    [InlineData("begin tran; select id as executed_id from {t}", 3)]
    [InlineData("declare @executed int = 1; begin tran; delete from {t}", 3)]
    [InlineData("begin tran; select 'exec', 1 as [exec it's]; delete from {t} /* a /* exec */ b */", 3)]
    [InlineData("; with x as (select 1 i) select * from x; begin tran; delete from {t}", 3)]
    [InlineData("(select 1); begin tran; delete from {t}", 3)]
    [InlineData("dbcc useroptions; begin tran; delete from {t}", 3)]
    [InlineData("checkpoint; begin tran; delete from {t}", 3)]
    [InlineData("again: begin tran; delete from {t}", 3)]
    [InlineData("begin tran; grant execute to public; delete from {t}", 3)]
    [InlineData("execute as user = 'dbo'; begin tran; delete from {t}", 3)]
    public async Task SqlServer_runs_what_it_ran_before(string script, long left)
    {
        var id = await Server("sqlserver");

        var result = await Run(id, script.Replace("{t}", t));
        await Run(id, $"drop view if exists {t}_v");

        Assert.Null(result.Error);
        Assert.Equal(left, await Rows(id));
    }

    [ServerFact("PG_TEST_SQLSERVER")]
    public async Task SqlServer_says_when_an_open_transaction_ended_a_script_early()
    {
        var id = await Server("sqlserver");
        await Run(id, $"create synonym {t}_s for sys.sp_executesql");
        try { Assert.NotNull((await Run(id, $"{t}_s N'begin tran'; delete from {t}; commit")).Error); }
        finally { await Run(id, $"drop synonym {t}_s"); }
    }

    // A procedure called without "exec" can leave the transaction open half way, from a batch of its own.
    [ServerFact("PG_TEST_SQLSERVER")]
    public async Task SqlServer_says_so_for_a_procedure_that_ends_a_script_early()
    {
        var id = await Server("sqlserver");
        Assert.Null((await Run(id, $"create procedure {t}_q as exec('begin tran')")).Error);
        try
        {
            Assert.Contains("Transaction count", (await Run(id, $"{t}_q; delete from {t}")).Error);
            Assert.Equal(3, await Rows(id));
        }
        finally { await Run(id, $"drop procedure {t}_q"); }
    }

    // However the name is written, the call is not a statement of the script itself.
    [ServerTheory("PG_TEST_SQLSERVER")]
    [InlineData("[{t}_p]", "[{t}_p]; delete from {t}")]
    [InlineData("[{t}_p]", "\"{t}_p\"; delete from {t}")]
    [InlineData("[{t}_p]", "/* c */ -- d\n[{t}_p] delete from {t}")]
    [InlineData("[{t}_p]", "[{t}_p]; insert into {t} values (9)")]
    [InlineData("[save#{t}]", "save#{t}; delete from {t}")]
    [InlineData("[select {t}]", "[select {t}]; delete from {t}")]
    public async Task SqlServer_says_so_however_the_procedure_is_named(string name, string script)
    {
        var id = await Server("sqlserver");
        Assert.Null((await Run(id, $"create procedure {name.Replace("{t}", t)} as exec('begin tran')")).Error);
        try
        {
            Assert.Contains("Transaction count", (await Run(id, script.Replace("{t}", t))).Error);
            Assert.Equal(3, await Rows(id));
        }
        finally { await Run(id, $"drop procedure {name.Replace("{t}", t)}"); }
    }

    // Options of a connection string that a stop needs otherwise.
    [ServerFact("PG_TEST_POSTGRES")]
    public async Task PostgreSql_runs_and_stops_with_multiplexing_in_the_connection_string()
    {
        var id = await Server("postgres");
        var many = db.Add(t + "many", "postgres", Environment.GetEnvironmentVariable("PG_TEST_POSTGRES") + ";Multiplexing=true").Id;
        var one = await Run(many, "select 1");
        db.ConsoleLimit = TimeSpan.FromSeconds(1);
        var stopped = await Run(many, $"select pg_sleep(4); delete from {t}");
        db.ConsoleLimit = TimeSpan.FromSeconds(60);
        db.Remove(many);

        Assert.Null(one.Error);
        Assert.Equal("The database did not answer in time.", stopped.Error);
        Assert.Equal(3, await Rows(id));
    }

    // The statement the limit stops is a write waiting for a lock, which gets it after the limit.
    [ServerFact("PG_TEST_MYSQL")]
    public async Task MySql_stops_a_write_waiting_for_a_lock_with_a_pool_of_one()
    {
        var id = await Server("mysql");
        var one = db.Add(t + "one", "mysql", Environment.GetEnvironmentVariable("PG_TEST_MYSQL") + ";Maximum Pool Size=1").Id;
        await using var other = new MySqlConnector.MySqlConnection(Environment.GetEnvironmentVariable("PG_TEST_MYSQL"));
        await other.OpenAsync();
        await using var hold = other.CreateCommand();
        hold.CommandText = $"begin; select * from {t} where id = 1 for update";
        await hold.ExecuteNonQueryAsync();
        db.ConsoleLimit = TimeSpan.FromSeconds(2);

        var write = Run(one, $"update {t} set id = id where id = 1; delete from {t} where id = 2");
        await Task.Delay(TimeSpan.FromSeconds(4));
        hold.CommandText = "rollback";
        await hold.ExecuteNonQueryAsync();
        var result = await write;
        db.ConsoleLimit = TimeSpan.FromSeconds(60);
        db.Remove(one);

        Assert.Equal("The database did not answer in time.", result.Error);
        Assert.Equal(3, await Rows(id));
    }

    // The driver gives up on a file only after the server has the script, unless it is told not to offer files at all.
    [ServerFact("PG_TEST_MYSQL")]
    public async Task MySql_stops_at_a_local_file_the_driver_will_not_send()
    {
        var id = await Server("mysql");
        var files = db.Add(t + "files", "mysql", Environment.GetEnvironmentVariable("PG_TEST_MYSQL") + ";AllowLoadLocalInfile=true").Id;

        var result = await Run(files, $"load data local infile '/nope' into table {t}; delete from {t}");
        db.Remove(files);

        Assert.NotNull(result.Error);
        Assert.Equal(3, await Rows(id));
    }

    // ── A connection string that names several servers ──

    // The same server under two names.
    static string Several(string provider, string options = "")
    {
        var cs = Environment.GetEnvironmentVariable(Variable(provider))!;
        if (provider == "mysql") return new MySqlConnector.MySqlConnectionStringBuilder(cs) { Server = "127.0.0.1,localhost" }.ConnectionString + options;
        var postgres = new Npgsql.NpgsqlConnectionStringBuilder(cs);
        postgres.Host = $"127.0.0.1:{postgres.Port},localhost:{postgres.Port}";
        return postgres.ConnectionString + options;
    }

    [ServerTheory("PG_TEST_MYSQL")]
    [InlineData(false, "")]
    [InlineData(true, "")]
    [InlineData(false, ";Load Balance=FailOver")]
    public Task MySql_stops_a_script_on_a_connection_with_several_servers(bool givesUp, string options) =>
        StopsDuring("mysql", "select sleep(4); delete from {t}", givesUp, Several("mysql", options));

    [ServerFact("PG_TEST_MYSQL")]
    public async Task MySql_goes_on_to_the_next_server_when_one_cannot_be_reached()
    {
        var cs = new MySqlConnector.MySqlConnectionStringBuilder(Environment.GetEnvironmentVariable("PG_TEST_MYSQL")!)
        { Server = "nothing.invalid,127.0.0.1", LoadBalance = MySqlConnector.MySqlLoadBalance.FailOver };
        var id = db.Add(t + "next", "mysql", cs.ConnectionString).Id;

        var result = await Run(id, "select 1");
        db.Remove(id);

        Assert.Null(result.Error);
    }

    // An empty name is not a server: tried as one, it costs a connect timeout.
    [ServerFact("PG_TEST_MYSQL")]
    public async Task MySql_ignores_a_stray_comma_between_servers()
    {
        var id = db.Add(t + "comma", "mysql", Environment.GetEnvironmentVariable("PG_TEST_MYSQL")!.Replace("Server=127.0.0.1", "Server=127.0.0.1,")).Id;

        for (var i = 0; i < 12; i++) Assert.Null((await db.QueryAsync(id, "select 1", 500, default).WaitAsync(TimeSpan.FromSeconds(5))).Error);
        db.Remove(id);
    }

    // A server that stops answering mid statement leaves the driver's cancel unanswered too.
    [ServerFact("PG_TEST_MYSQL")]
    public async Task MySql_returns_when_the_server_stops_answering()
    {
        var cs = new MySqlConnector.MySqlConnectionStringBuilder(Environment.GetEnvironmentVariable("PG_TEST_MYSQL")!);
        using var proxy = new StallingProxy(cs.Server, (int)cs.Port);
        cs.Server = "127.0.0.1";
        cs.Port = (uint)proxy.Port;
        var id = db.Add(t + "proxy", "mysql", cs.ConnectionString).Id;
        db.ConsoleLimit = TimeSpan.FromSeconds(1);

        var run = db.QueryAsync(id, "select sleep(8)", 500, default);
        await Task.Delay(TimeSpan.FromMilliseconds(500));
        proxy.Stall();
        var result = await run.WaitAsync(TimeSpan.FromSeconds(90));
        db.Remove(id);

        Assert.NotNull(result.Error);
    }

    // ── A SQL Server that stops answering ──

    const string Late = "The database did not answer in time.";
    const string Left = " The console could not safely end its session, so the script may still be running on the server.";

    /// <summary>A saved SQL Server connection that goes through a proxy, which can stop passing on what is said.</summary>
    (string Id, string Cs, StallingProxy Proxy) Stallable()
    {
        var cs = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("PG_TEST_SQLSERVER")!);
        var server = cs.DataSource.Split(',');
        var proxy = new StallingProxy(server[0], server.Length > 1 ? int.Parse(server[1]) : 1433);
        cs.DataSource = $"127.0.0.1,{proxy.Port}";
        var id = db.Add(t + "proxy", "sqlserver", cs.ConnectionString).Id;
        saved.Add(("sqlserver", id));
        return (id, cs.ConnectionString, proxy);
    }

    [ServerTheory("PG_TEST_SQLSERVER")]
    [InlineData("waitfor delay '00:00:08'", false)]
    [InlineData("select 1; waitfor delay '00:00:08'", false)]
    [InlineData("waitfor delay '00:00:08'", true)]
    public async Task SqlServer_returns_when_the_server_stops_answering_a_run(string script, bool givesUp)
    {
        var (id, _, proxy) = Stallable();
        using var _ = proxy;
        // Logged in already, so that the stall falls on the script and not on a slow login.
        Assert.Null((await Run(id, "select 1")).Error);
        db.ConsoleLimit = givesUp ? TimeSpan.FromSeconds(60) : TimeSpan.FromSeconds(1);
        using var givenUp = new CancellationTokenSource();

        var run = db.QueryAsync(id, script, 500, givenUp.Token);
        await Task.Delay(TimeSpan.FromMilliseconds(500));
        proxy.Stall();
        if (givesUp) givenUp.Cancel();
        var result = await run.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal((givesUp ? "The run was stopped." : Late) + Left, result.Error);
    }

    // Its connection comes from the pool, so nothing is asked of the server until the script is sent.
    [ServerTheory("PG_TEST_SQLSERVER")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SqlServer_returns_from_a_run_on_a_server_already_silent(bool pooled)
    {
        var (id, _, proxy) = Stallable();
        using var _ = proxy;
        if (pooled) Assert.Null((await Run(id, "select 1")).Error);
        proxy.Stall();
        db.ConsoleLimit = TimeSpan.FromSeconds(1);

        var result = await db.QueryAsync(id, "select 1", 500, default).WaitAsync(TimeSpan.FromSeconds(30));

        // With no connection, nothing was sent.
        Assert.Equal(pooled ? Late + Left : Late, result.Error);
    }

    [ServerTheory("PG_TEST_SQLSERVER")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SqlServer_returns_from_the_schema_of_a_silent_server(bool pooled)
    {
        var (id, _, proxy) = Stallable();
        using var _ = proxy;
        if (pooled) Assert.Null((await Run(id, "select 1")).Error);
        proxy.Stall();
        db.ConsoleLimit = TimeSpan.FromSeconds(1);

        var error = await Assert.ThrowsAsync<ApiException>(
            () => db.SchemaAsync(id, default).WaitAsync(TimeSpan.FromSeconds(30)));

        Assert.Equal(Late, error.Message);
    }

    // Silent from the moment the query is sent: first for its plan.
    [ServerTheory("PG_TEST_SQLSERVER")]
    [InlineData("explain")]
    [InlineData("benchmark")]
    public async Task SqlServer_returns_from_a_plan_of_a_silent_server(string what)
    {
        var (id, silent) = Silenced("sys.all_columns");
        using var _ = silent.Proxy;
        db.PlanTimeout = db.BenchmarkLimit = TimeSpan.FromSeconds(3);

        var error = await Assert.ThrowsAsync<ApiException>(() => (what == "explain"
            ? (Task)db.ExplainConsoleAsync(id, "select name from sys.all_columns", default)
            : db.BenchmarkAsync(id, "select name from sys.all_columns", default)).WaitAsync(TimeSpan.FromSeconds(30)));

        Assert.True(silent.Happened());
        Assert.Equal(Late, error.Message);
    }

    // Silent once the first query has run: what was measured is still shown.
    [ServerFact("PG_TEST_SQLSERVER")]
    public async Task SqlServer_keeps_what_it_measured_on_a_server_that_goes_silent()
    {
        var (id, silent) = Silenced("sys.all_columns", after: 2); // once for its plan, once to run
        using var _ = silent.Proxy;
        db.BenchmarkLimit = TimeSpan.FromSeconds(5);

        var result = await db.BenchmarkAsync(id, "select 1; select name from sys.all_columns", default).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.True(silent.Happened() && result.TimedOut);
        Assert.Equal(1, result.Queries[0].Rows);
    }

    /// <summary>A saved SQL Server connection that goes silent when a client says <paramref name="word"/>.</summary>
    (string Id, (RelayProxy Proxy, Func<bool> Happened) Silent) Silenced(string word, int after = 1)
    {
        var cs = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("PG_TEST_SQLSERVER")!);
        var server = cs.DataSource.Split(',');
        var said = 0;
        // Encrypted only to log in, so that the proxy reads the queries, which are sent as UTF-16.
        var proxy = new RelayProxy(server[0], server.Length > 1 ? int.Parse(server[1]) : 1433,
            swallows: bytes => bytes.IndexOf(Encoding.Unicode.GetBytes(word)) >= 0 && ++said >= after || said >= after);
        (cs.DataSource, cs.Encrypt) = ($"127.0.0.1,{proxy.Port}", false);
        var id = db.Add(t + "proxy", "sqlserver", cs.ConnectionString).Id;
        saved.Add(("sqlserver", id));
        return (id, (proxy, () => said >= after));
    }

    // Primary keys are read last, and a schema without them must not pass for the whole one.
    [ServerFact("PG_TEST_SQLSERVER")]
    public async Task SqlServer_does_not_give_a_schema_without_its_keys_for_a_server_that_goes_silent()
    {
        var cs = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("PG_TEST_SQLSERVER")!);
        var server = cs.DataSource.Split(',');
        var silent = false;
        // Encrypted only to log in, so that the proxy reads the queries, which are sent as UTF-16.
        using var proxy = new RelayProxy(server[0], server.Length > 1 ? int.Parse(server[1]) : 1433,
            swallows: said => silent |= said.IndexOf(Encoding.Unicode.GetBytes("'PRIMARY KEY'")) >= 0);
        (cs.DataSource, cs.Encrypt) = ($"127.0.0.1,{proxy.Port}", false);
        var id = db.Add(t + "proxy", "sqlserver", cs.ConnectionString).Id;
        saved.Add(("sqlserver", id));
        db.ConsoleLimit = TimeSpan.FromSeconds(3);

        var error = await Assert.ThrowsAsync<ApiException>(
            () => db.SchemaAsync(id, default).WaitAsync(TimeSpan.FromSeconds(30)));

        Assert.True(silent);
        Assert.Equal(Late, error.Message);
    }

    [ServerTheory("PG_TEST_SQLSERVER")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SqlServer_returns_from_the_test_of_a_silent_server(bool pooled)
    {
        var (id, cs, proxy) = Stallable();
        using var _ = proxy;
        if (pooled) Assert.Null((await Run(id, "select 1")).Error);
        proxy.Stall();

        var test = await db.TestRawAsync("sqlserver", cs, default).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal((false, Late), (test.Ok, test.Error));
    }

    // Between two statements a server has nothing to cancel.
    [ServerTheory("PG_TEST_POSTGRES")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PostgreSql_stops_a_script_given_up_on_between_statements(bool several)
    {
        var id = await Server("postgres");
        var runs = several ? db.Add(t + "several", "postgres", Several("postgres")).Id : id;
        var script = string.Concat(Enumerable.Repeat("select length(md5(repeat('x', 100000)));", 5000)) + $"delete from {t}";

        for (var i = 0; i < 100; i++)
        {
            using var givenUp = new CancellationTokenSource(TimeSpan.FromMilliseconds(20 + i * 7));
            await Run(runs, script, givenUp.Token);
        }

        await Task.Delay(TimeSpan.FromSeconds(4));
        if (several) db.Remove(runs);
        Assert.Equal(3, await Rows(id));
    }

    // A connection that was killed must not be the one the next run gets.
    [ServerTheory("PG_TEST_POSTGRES")]
    [InlineData("postgres", "select pg_sleep(4)")]
    public Task PostgreSql_runs_the_next_script_after_a_stop(string provider, string sleep) => RunsAfterAStop(provider, sleep);

    [ServerTheory("PG_TEST_MYSQL")]
    [InlineData("mysql", "select sleep(4)")]
    public Task MySql_runs_the_next_script_after_a_stop(string provider, string sleep) => RunsAfterAStop(provider, sleep);

    [ServerTheory("PG_TEST_SQLSERVER")]
    [InlineData("sqlserver", "waitfor delay '00:00:04'")]
    public Task SqlServer_runs_the_next_script_after_a_stop(string provider, string sleep) => RunsAfterAStop(provider, sleep);

    async Task RunsAfterAStop(string provider, string sleep)
    {
        var id = await Server(provider);
        for (var i = 0; i < 5; i++)
        {
            db.ConsoleLimit = TimeSpan.FromMilliseconds(500);
            await Run(id, sleep);
            db.ConsoleLimit = TimeSpan.FromSeconds(60);
            Assert.Equal(3, await Rows(id));
        }
    }

    [ServerFact("PG_TEST_MYSQL")]
    public async Task MySql_stops_at_the_limit_with_a_pool_of_one()
    {
        var id = await Server("mysql");
        var one = db.Add(t + "one", "mysql", Environment.GetEnvironmentVariable("PG_TEST_MYSQL") + ";Maximum Pool Size=1").Id;
        db.ConsoleLimit = TimeSpan.FromSeconds(2);
        var result = await Run(one, $"select sleep(4); delete from {t}");
        db.ConsoleLimit = TimeSpan.FromSeconds(60);
        db.Remove(one);
        Assert.Equal("The database did not answer in time.", result.Error);
        Assert.Equal(3, await Rows(id));
    }

    [ServerFact("PG_TEST_POSTGRES")]
    public async Task PostgreSql_stops_a_large_script_given_up_on_while_it_is_sent()
    {
        var id = await Server("postgres");
        var pad = "/* " + new string('x', 8_000_000) + " */ ";

        for (var i = 0; i < 60; i++)
        {
            using var givenUp = new CancellationTokenSource(TimeSpan.FromMilliseconds(i));
            await Run(id, $"{pad}select pg_sleep(3); delete from {t}", givenUp.Token);
        }

        await Task.Delay(TimeSpan.FromSeconds(4));
        Assert.Equal(3, await Rows(id));
    }

    // ── A stop ──

    async Task StopsDuring(string provider, string script, bool givesUp, string? connection = null)
    {
        var id = await Server(provider);
        var runs = connection is null ? id : db.Add(t + "other", provider, connection).Id;
        if (!givesUp) db.ConsoleLimit = TimeSpan.FromSeconds(2);
        using var givenUp = new CancellationTokenSource();
        if (givesUp) givenUp.CancelAfter(TimeSpan.FromSeconds(2));

        var result = await Run(runs, script.Replace("{t}", t), givenUp.Token);
        db.ConsoleLimit = TimeSpan.FromSeconds(60);
        if (connection is not null) db.Remove(runs);

        if (givesUp) Assert.NotNull(result.Error);
        else Assert.Equal("The database did not answer in time.", result.Error);
        // Long enough for what is left of the script to run, if the server went on with it.
        await Task.Delay(TimeSpan.FromSeconds(4));
        Assert.Equal(3, await Rows(id));
    }

    [ServerTheory("PG_TEST_POSTGRES")]
    [InlineData("select pg_sleep(4); delete from {t}", false)]
    [InlineData("select pg_sleep(4); delete from {t}", true)]
    [InlineData("begin; delete from {t}; select pg_sleep(4); commit", false)]
    public Task PostgreSql_stops_a_script(string script, bool givesUp) => StopsDuring("postgres", script, givesUp);

    // A handler that names the cancel keeps the script going past it, but not past the end of its session.
    [ServerTheory("PG_TEST_POSTGRES")]
    [InlineData("query_canceled", false)]
    [InlineData("query_canceled", true)]
    [InlineData("Operator_Intervention", false)]
    [InlineData("sqlstate '57014'", false)]
    [InlineData("sqlstate $q$57014$q$", false)]
    public Task PostgreSql_stops_a_script_that_catches_the_cancel(string condition, bool givesUp) => StopsDuring("postgres",
        $"do $$ begin perform pg_sleep(4); exception when {condition} then null; end $$; delete from {{t}}", givesUp);

    static string Handled(string body) => $"do $$ begin {body}; exception when query_canceled then null; end $$";

    // Ending the session must not wait for a connection to be opened: the script would go on until it was.
    [ServerFact("PG_TEST_POSTGRES")]
    public async Task PostgreSql_ends_a_script_that_catches_the_cancel_without_waiting_for_a_connection()
    {
        var id = await Server("postgres");
        var (host, port) = Address("postgres");
        using var proxy = new RelayProxy(host, port, opening: _ => { Thread.Sleep(3000); return Opening.Passed; });
        var runs = db.Add(t + "far", "postgres", Through("postgres", proxy)).Id;
        db.ConsoleLimit = TimeSpan.FromSeconds(4);

        var result = await Run(runs, $"select pg_sleep(5); delete from {t}; {Handled("null")}");
        db.ConsoleLimit = TimeSpan.FromSeconds(60);
        db.Remove(runs);

        Assert.Equal("The database did not answer in time.", result.Error);
        await Task.Delay(TimeSpan.FromSeconds(5));
        Assert.Equal(3, await Rows(id));
    }

    [ServerFact("PG_TEST_POSTGRES")]
    public async Task PostgreSql_runs_a_script_that_catches_the_cancel_when_no_other_connection_is_let_in()
    {
        var id = await Server("postgres");
        var (host, port) = Address("postgres");
        using var proxy = new RelayProxy(host, port, opening: _ => Opening.Lost);
        var runs = db.Add(t + "alone", "postgres", Through("postgres", proxy)).Id;

        var result = await Run(runs, Handled($"delete from {t}"));
        db.Remove(runs);

        Assert.Null(result.Error);
        Assert.Equal(0, await Rows(id));
    }

    // The script names the condition, but no handler is at work at the stop: the connection opened ahead, gone or
    // silent by then, must not keep the cancel waiting.
    [ServerFact("PG_TEST_POSTGRES")]
    public async Task PostgreSql_cancels_when_the_connection_opened_ahead_is_gone_and_a_new_one_is_slow()
    {
        var (host, port) = Address("postgres");
        var startups = 0;
        using var proxy = new RelayProxy(host, port, opening: said =>
        {
            // The connection opened ahead passes at once, as a cancel request (16 bytes) does. Later ones are slow.
            if (said.Length != 16 && Interlocked.Increment(ref startups) > 1) Thread.Sleep(3000);
            return Opening.Passed;
        });
        await CancelsWithoutTheConnectionOpenedAhead(proxy, ";Options=-c idle_session_timeout=500");
    }

    [ServerFact("PG_TEST_POSTGRES")]
    public async Task PostgreSql_cancels_when_the_connection_opened_ahead_stops_answering()
    {
        var (host, port) = Address("postgres");
        var swallowed = 0;
        using var proxy = new RelayProxy(host, port, swallows: said =>
            said.IndexOf("pg_terminate_backend"u8) >= 0 && Interlocked.Increment(ref swallowed) == 1);
        await CancelsWithoutTheConnectionOpenedAhead(proxy);
        Assert.NotEqual(0, swallowed);
    }

    // The server can take a while to end the session: the cancel waits for it, or the script would swallow it.
    [ServerFact("PG_TEST_POSTGRES")]
    public async Task PostgreSql_stops_a_script_that_catches_the_cancel_when_ending_it_takes_a_second()
    {
        var (host, port) = Address("postgres");
        using var proxy = new RelayProxy(host, port, swallows: said =>
        {
            if (said.IndexOf("pg_terminate_backend"u8) >= 0) Thread.Sleep(1000);
            return false;
        });
        await StopsDuring("postgres", Handled("perform pg_sleep(4)") + "; delete from {t}", false, Through("postgres", proxy));
    }

    async Task CancelsWithoutTheConnectionOpenedAhead(RelayProxy proxy, string options = "")
    {
        var id = await Server("postgres");
        var runs = db.Add(t + "ahead", "postgres", Through("postgres", proxy) + options).Id;
        db.ConsoleLimit = TimeSpan.FromSeconds(2);

        await Run(runs, $"select pg_sleep(6); delete from {t} -- query_canceled");
        db.ConsoleLimit = TimeSpan.FromSeconds(60);
        db.Remove(runs);

        await Task.Delay(TimeSpan.FromSeconds(7));
        Assert.Equal(3, await Rows(id));
    }

    // The limit fires while rows are read, when no statement of the script is being waited for.
    [ServerFact("PG_TEST_POSTGRES")]
    public async Task PostgreSql_stops_a_script_while_reading_its_rows()
    {
        var id = await Server("postgres");
        db.ConsoleLimit = TimeSpan.FromMilliseconds(300);

        var result = await Run(id, $"select generate_series(1, 30000000); delete from {t}");
        db.ConsoleLimit = TimeSpan.FromSeconds(60);

        Assert.Equal("The database did not answer in time.", result.Error);
        await Task.Delay(TimeSpan.FromSeconds(4));
        Assert.Equal(3, await Rows(id));
    }

    [ServerTheory("PG_TEST_MYSQL")]
    [InlineData("select sleep(4); delete from {t}", false)]
    [InlineData("select sleep(4); delete from {t}", true)]
    [InlineData("do sleep(4); delete from {t}", false)]
    [InlineData("begin; delete from {t}; select sleep(4); commit", false)]
    [InlineData("select 1; select sleep(4); delete from {t}", true)]
    public Task MySql_stops_a_script(string script, bool givesUp) => StopsDuring("mysql", script, givesUp);

    [ServerTheory("PG_TEST_SQLSERVER")]
    [InlineData("waitfor delay '00:00:04'; delete from {t}", false)]
    [InlineData("waitfor delay '00:00:04'; delete from {t}", true)]
    [InlineData("begin tran; delete from {t}; waitfor delay '00:00:04'; commit", false)]
    public Task SqlServer_stops_a_script(string script, bool givesUp) => StopsDuring("sqlserver", script, givesUp);

    // ── What a stop may do to others ──

    /// <summary>The saved connection string, reaching the server through the proxy.</summary>
    static string Through(string provider, RelayProxy proxy, string? user = null, string? password = null)
    {
        var cs = Environment.GetEnvironmentVariable(Variable(provider))!;
        // Without encryption, so that the proxy reads what is said.
        if (provider == "mysql")
            return new MySqlConnector.MySqlConnectionStringBuilder(cs)
            { Server = "127.0.0.1", Port = (uint)proxy.Port, SslMode = MySqlConnector.MySqlSslMode.None, AllowPublicKeyRetrieval = true }.ConnectionString;
        var postgres = new Npgsql.NpgsqlConnectionStringBuilder(cs) { Host = "127.0.0.1", Port = proxy.Port, SslMode = Npgsql.SslMode.Disable };
        if (user is not null) (postgres.Username, postgres.Password) = (user, password);
        return postgres.ConnectionString;
    }

    static (string Host, int Port) Address(string provider)
    {
        var cs = Environment.GetEnvironmentVariable(Variable(provider))!;
        if (provider == "mysql")
        {
            var mysql = new MySqlConnector.MySqlConnectionStringBuilder(cs);
            return (mysql.Server, (int)mysql.Port);
        }
        var postgres = new Npgsql.NpgsqlConnectionStringBuilder(cs);
        return (postgres.Host!, postgres.Port);
    }

    // A balancer or a proxy may give the console a number that is another session's on the server it reaches.
    async Task SparesOnAStop(string provider, DbConnection victim, Func<Memory<byte>, bool> renumber, string sleep)
    {
        var (host, port) = Address(provider);
        using var proxy = new RelayProxy(host, port, renumber);
        var runs = db.Add(t + "numbered", provider, Through(provider, proxy)).Id;
        db.ConsoleLimit = TimeSpan.FromSeconds(1);
        await Run(runs, sleep);
        db.ConsoleLimit = TimeSpan.FromSeconds(60);
        db.Remove(runs);

        Assert.True(proxy.Changed, "The console was not given the other session's number.");
        await using var ping = victim.CreateCommand();
        ping.CommandText = "select 1";
        Assert.Equal(1, Convert.ToInt32(await ping.ExecuteScalarAsync()));
    }

    [ServerFact("PG_TEST_POSTGRES")]
    public async Task PostgreSql_ends_no_session_that_is_not_the_consoles()
    {
        await using var victim = new Npgsql.NpgsqlConnection(Environment.GetEnvironmentVariable("PG_TEST_POSTGRES") + ";Pooling=false");
        await victim.OpenAsync();
        var number = victim.ProcessID;

        await SparesOnAStop("postgres", victim, bytes =>
        {
            // BackendKeyData: "K", its length of 12, the process id and the secret key.
            var at = bytes.Span.IndexOf("K\0\0\0\u000c"u8);
            if (at < 0) return false;
            BinaryPrimitives.WriteInt32BigEndian(bytes.Span[(at + 5)..], number);
            return true;
        }, "select pg_sleep(3)");
    }

    [ServerFact("PG_TEST_MYSQL")]
    public async Task MySql_ends_no_session_that_is_not_the_consoles()
    {
        await using var victim = new MySqlConnector.MySqlConnection(Environment.GetEnvironmentVariable("PG_TEST_MYSQL") + ";Pooling=false");
        await victim.OpenAsync();
        var number = victim.ServerThread;

        await SparesOnAStop("mysql", victim, bytes => Renumber(bytes.Span, number), "select sleep(3)");
    }

    // The greeting: a header of 4 bytes, the protocol 10, the version up to a zero, then the thread id.
    static bool Renumber(Span<byte> said, int number)
    {
        if (said[4] != 10) return false;
        var at = 5 + said[5..].IndexOf((byte)0) + 1;
        BinaryPrimitives.WriteInt32LittleEndian(said[at..], number);
        return true;
    }

    // ── MySQL behind a proxy or a balancer ──

    const string Unanswered = "The database did not answer in time.";
    const string StillRunning = Unanswered + " The console could not safely end its session, so the script may still be running on the server.";

    /// <summary>The <c>kill</c> statements said through a proxy, the driver's <c>KILL QUERY</c> among them.</summary>
    sealed class Kills
    {
        readonly ConcurrentQueue<string> said = new();

        public void Hear(ReadOnlySpan<byte> packet)
        {
            var text = Encoding.Latin1.GetString(packet);
            if (text.IndexOf("kill ", StringComparison.OrdinalIgnoreCase) is var at and >= 0) said.Enqueue(text[at..]);
        }

        public string[] All => [.. said];
    }

    // Changed by one character, the question is answered as another server would answer it.
    static bool AskedOfAnotherServer(Span<byte> said)
    {
        var at = said.IndexOf("concat_ws(':'"u8);
        if (at >= 0) said[at + "concat_ws('"u8.Length] = (byte)';';
        return at >= 0;
    }

    static async Task<MySqlConnector.MySqlConnection> Victim()
    {
        var victim = new MySqlConnector.MySqlConnection(Environment.GetEnvironmentVariable("PG_TEST_MYSQL") + ";Pooling=false");
        await victim.OpenAsync();
        return victim;
    }

    // An interrupted "sleep" answers 1.
    static async Task<int> Sleep(MySqlConnector.MySqlConnection conn, int seconds)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"select sleep({seconds})";
        return Convert.ToInt32(await cmd.ExecuteScalarAsync());
    }

    async Task<(QueryResult Result, TimeSpan Took)> RunsThrough(RelayProxy proxy, string script, bool givesUp = false)
    {
        var runs = db.Add(t + "proxied", "mysql", Through("mysql", proxy)).Id;
        if (!givesUp) db.ConsoleLimit = TimeSpan.FromSeconds(1);
        using var givenUp = new CancellationTokenSource();
        if (givesUp) givenUp.CancelAfter(TimeSpan.FromSeconds(1));
        var clock = System.Diagnostics.Stopwatch.StartNew();

        var result = await Run(runs, script.Replace("{t}", t), givenUp.Token);
        var took = clock.Elapsed;
        db.ConsoleLimit = TimeSpan.FromSeconds(60);
        db.Remove(runs);
        return (result, took);
    }

    // The number of the greeting is another session's, and the one the server gives is the console's.
    [ServerTheory("PG_TEST_MYSQL")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MySql_ends_its_own_session_behind_a_proxy_that_renumbers(bool givesUp)
    {
        var id = await Server("mysql");
        var (host, port) = Address("mysql");
        await using var victim = await Victim();
        var number = victim.ServerThread;
        var kills = new Kills();
        using var proxy = new RelayProxy(host, port, bytes => Renumber(bytes.Span, number), swallows: said => { kills.Hear(said); return false; });
        var untouched = Sleep(victim, 5);

        var (result, _) = await RunsThrough(proxy, "select sleep(4); delete from {t}", givesUp);

        Assert.True(proxy.Changed, "The console was not given the other session's number.");
        if (givesUp) Assert.NotNull(result.Error);
        else Assert.Equal(Unanswered, result.Error);
        Assert.Equal(0, await untouched);
        Assert.Equal(3, await Rows(id));
        Assert.DoesNotContain(kills.All, kill => kill.Contains($" {number}"));
        Assert.NotEmpty(kills.All);
    }

    [ServerFact("PG_TEST_MYSQL")]
    public async Task MySql_tries_again_until_it_reaches_the_server_of_its_session()
    {
        var id = await Server("mysql");
        var (host, port) = Address("mysql");
        var kills = new Kills();
        var asked = 0;
        // The first to ask which server this is, is the console itself. The two that follow reach another one.
        using var balanced = new RelayProxy(host, port, swallows: said =>
        {
            kills.Hear(said);
            if (said.IndexOf("concat_ws"u8) >= 0 && Interlocked.Increment(ref asked) is 2 or 3) AskedOfAnotherServer(said);
            return false;
        });

        var (result, _) = await RunsThrough(balanced, "select sleep(4); delete from {t}");

        Assert.Equal(Unanswered, result.Error);
        await Task.Delay(TimeSpan.FromSeconds(4));
        Assert.Equal(3, await Rows(id));
        Assert.StartsWith("kill ", Assert.Single(kills.All));
    }

    // A balancer that picks the least busy server gives the same other one again while nothing is kept open there.
    [ServerFact("PG_TEST_MYSQL")]
    public async Task MySql_reaches_its_server_through_a_balancer_that_picks_the_least_busy()
    {
        var id = await Server("mysql");
        var (host, port) = Address("mysql");
        var kills = new Kills();
        var asked = 0;
        RelayProxy? balancer = null;
        using var proxy = balancer = new RelayProxy(host, port, swallows: said =>
        {
            kills.Hear(said);
            if (said.IndexOf("concat_ws"u8) >= 0 && Interlocked.Increment(ref asked) > 1 && balancer!.Busy < 2) AskedOfAnotherServer(said);
            return false;
        });

        var (result, _) = await RunsThrough(proxy, "select sleep(4); delete from {t}");

        Assert.Equal(Unanswered, result.Error);
        await Task.Delay(TimeSpan.FromSeconds(4));
        Assert.Equal(3, await Rows(id));
        Assert.StartsWith("kill ", Assert.Single(kills.All));
    }

    // A server with no room for another connection has one again a little later.
    [ServerFact("PG_TEST_MYSQL")]
    public async Task MySql_ends_its_session_after_many_refused_connections()
    {
        var id = await Server("mysql");
        var (host, port) = Address("mysql");
        var refused = 0;
        using var proxy = new RelayProxy(host, port, refuses: () => Interlocked.Increment(ref refused) <= 5);

        var (result, _) = await RunsThrough(proxy, "select sleep(5); delete from {t}");

        Assert.Equal(Unanswered, result.Error);
        await Task.Delay(TimeSpan.FromSeconds(5));
        Assert.Equal(3, await Rows(id));
    }

    // Behind a balancer that never gives the server of the session again, or one that stops answering there.
    [ServerTheory("PG_TEST_MYSQL")]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task MySql_sends_no_kill_and_says_so_when_its_session_cannot_be_proven(bool silent, bool givesUp)
    {
        await Server("mysql");
        var (host, port) = Address("mysql");
        var kills = new Kills();
        var asked = 0;
        using var proxy = new RelayProxy(host, port, swallows: said =>
        {
            kills.Hear(said);
            // The first to ask which server this is, is the console itself.
            if (said.IndexOf("concat_ws"u8) < 0 || Interlocked.Increment(ref asked) == 1) return false;
            AskedOfAnotherServer(said);
            return silent;
        });

        var (result, took) = await RunsThrough(proxy, "select sleep(15); delete from {t}", givesUp);

        if (givesUp) Assert.Contains("may still be running", result.Error);
        else Assert.Equal(StillRunning, result.Error);
        Assert.InRange(took, TimeSpan.Zero, TimeSpan.FromSeconds(10));
        // A driver sends its cancel some seconds after the stop.
        await Task.Delay(TimeSpan.FromSeconds(8));
        Assert.Empty(kills.All);
    }

    // The console's own connection is cut just after the limit, while its session is still not proven.
    [ServerFact("PG_TEST_MYSQL")]
    public async Task MySql_says_the_script_may_still_run_when_its_connection_is_cut_after_the_stop()
    {
        await Server("mysql");
        var (host, port) = Address("mysql");
        var kills = new Kills();
        var asked = 0;
        using var proxy = new RelayProxy(host, port, swallows: said =>
        {
            kills.Hear(said);
            // The first to ask which server this is, is the console itself; the others get no answer.
            return said.IndexOf("concat_ws"u8) >= 0 && Interlocked.Increment(ref asked) > 1;
        });
        var cut = Task.Run(async () => { await Task.Delay(TimeSpan.FromSeconds(2.5)); proxy.CutTheFirst(); });

        var (result, _) = await RunsThrough(proxy, "select sleep(12); delete from {t}");
        await cut;

        Assert.Equal(StillRunning, result.Error);
        Assert.Empty(kills.All);
    }

    // The ending gives up just before the answer, on a run that already lost its connection.
    [ServerFact("PG_TEST_MYSQL")]
    public async Task MySql_says_so_however_soon_the_ending_gives_up_on_a_cut_connection()
    {
        await Server("mysql");
        var (host, port) = Address("mysql");
        for (var i = 0; i < 12; i++)
        {
            var asked = 0;
            using var proxy = new RelayProxy(host, port, swallows: said =>
            {
                // The first to ask which server this is, is the console itself; the others reach another one, slowly.
                if (said.IndexOf("concat_ws"u8) < 0 || Interlocked.Increment(ref asked) == 1) return false;
                Thread.Sleep(100);
                AskedOfAnotherServer(said);
                return false;
            });
            var cut = Task.Run(async () => { await Task.Delay(TimeSpan.FromSeconds(1.6)); proxy.CutTheFirst(); });

            var (result, _) = await RunsThrough(proxy, "select repeat('x', 100000); select sleep(5)");
            await cut;

            Assert.Equal(StillRunning, result.Error);
        }
    }

    // The driver's own time limit, past the console's, must give up on the connection without a "kill" too.
    [ServerFact("PG_TEST_MYSQL")]
    public async Task MySql_sends_no_kill_when_the_drivers_time_limit_passes()
    {
        await Server("mysql");
        var (host, port) = Address("mysql");
        var kills = new Kills();
        var asked = 0;
        using var proxy = new RelayProxy(host, port, swallows: said =>
        {
            kills.Hear(said);
            if (said.IndexOf("concat_ws"u8) >= 0 && Interlocked.Increment(ref asked) > 1) AskedOfAnotherServer(said);
            return false;
        });

        await RunsThrough(proxy, "select sleep(40); delete from {t}");
        // The limit of a second, and the half minute the driver is given past it.
        await Task.Delay(TimeSpan.FromSeconds(34));

        Assert.Empty(kills.All);
    }

    // Stopped while connecting or asking which server this is: nothing of the script has been sent, and no "kill" either.
    [ServerTheory("PG_TEST_MYSQL")]
    [InlineData("SET NAMES")]
    [InlineData("concat_ws")]
    public async Task MySql_sends_no_kill_when_stopped_before_it_knows_its_session(string slow)
    {
        var id = await Server("mysql");
        var (host, port) = Address("mysql");
        await using var victim = await Victim();
        var number = victim.ServerThread;
        var kills = new Kills();
        using var proxy = new RelayProxy(host, port, bytes => Renumber(bytes.Span, number), swallows: said =>
        {
            kills.Hear(said);
            if (said.IndexOf(Encoding.ASCII.GetBytes(slow)) >= 0) Thread.Sleep(3000);
            return false;
        });
        var untouched = Sleep(victim, 5);

        var (result, _) = await RunsThrough(proxy, "delete from {t}");

        Assert.Equal(Unanswered, result.Error);
        Assert.Equal(0, await untouched);
        Assert.Empty(kills.All);
        Assert.Equal(3, await Rows(id));
    }

    // ProxySQL answers this question with a number of its own, the one its "kill" goes by, only when asked in these words.
    [ServerFact("PG_TEST_MYSQL")]
    public async Task MySql_asks_for_its_number_as_a_proxy_expects()
    {
        var (host, port) = Address("mysql");
        await Server("mysql");
        var said = new ConcurrentQueue<string>();
        using var proxy = new RelayProxy(host, port, swallows: packet => { said.Enqueue(Encoding.Latin1.GetString(packet)); return false; });

        var (result, _) = await RunsThrough(proxy, "select 1");

        Assert.Null(result.Error);
        Assert.Contains(said, text => text.EndsWith("select connection_id()", StringComparison.OrdinalIgnoreCase));
    }

    // Behind a balancer, the connection a stop makes can reach another server, where the number is someone else's.
    static async Task SparesOnAnotherServer(string provider, DbConnection victim, Func<int> number)
    {
        await victim.OpenAsync();

        var ended = await DbService.EndSession(victim, Environment.GetEnvironmentVariable(Variable(provider))!, new(number(), "another server"));

        Assert.False(ended);
        await using var ping = victim.CreateCommand();
        ping.CommandText = "select 1";
        Assert.Equal(1, Convert.ToInt32(await ping.ExecuteScalarAsync()));
    }

    [ServerFact("PG_TEST_POSTGRES")]
    public async Task PostgreSql_ends_no_session_of_another_server()
    {
        await using var victim = new Npgsql.NpgsqlConnection(Environment.GetEnvironmentVariable("PG_TEST_POSTGRES") + ";Pooling=false");
        await SparesOnAnotherServer("postgres", victim, () => victim.ProcessID);
    }

    [ServerFact("PG_TEST_MYSQL")]
    public async Task MySql_ends_no_session_of_another_server()
    {
        await using var victim = new MySqlConnector.MySqlConnection(Environment.GetEnvironmentVariable("PG_TEST_MYSQL") + ";Pooling=false");
        await SparesOnAnotherServer("mysql", victim, () => victim.ServerThread);
    }

    // "server_id" and the port alone can be alike on two servers.
    [ServerFact("PG_TEST_MYSQL")]
    public async Task MySql_tells_a_server_by_its_uuid()
    {
        await using var conn = new MySqlConnector.MySqlConnection(Environment.GetEnvironmentVariable("PG_TEST_MYSQL"));
        await conn.OpenAsync();
        await using var ask = conn.CreateCommand();
        ask.CommandText = "select @@server_uuid";
        var uuid = (await ask.ExecuteScalarAsync())!.ToString()!;

        var session = await DbService.SessionOf(conn, TimeSpan.FromSeconds(5), default);

        Assert.Contains(uuid, session.Server);
    }

    // The pool can hand out a connection the server has ended since: the run says what the server said.
    [ServerFact("PG_TEST_POSTGRES")]
    public async Task PostgreSql_says_why_a_pooled_connection_is_dead()
    {
        var id = await Server("postgres");
        var named = db.Add(t + "dead", "postgres", Environment.GetEnvironmentVariable("PG_TEST_POSTGRES") + $";Application Name={t}").Id;
        Assert.Null((await Run(named, "select 1")).Error);
        Assert.Null((await Run(id, $"select pg_terminate_backend(pid) from pg_stat_activity where application_name = '{t}'")).Error);
        await Task.Delay(500);

        var result = await Run(named, "select 1");
        db.Remove(named);

        Assert.Contains("terminating connection", result.Error);
    }

    // Ending a session can take longer than it is given, and by then the driver has given up on the run.
    [ServerFact("PG_TEST_POSTGRES")]
    public async Task PostgreSql_stops_a_script_whose_session_is_slow_to_be_ended()
    {
        var id = await Server("postgres");
        var (host, port) = Address("postgres");
        var startups = 0;
        // The driver's cancel is lost, and the first connection made to end the session gets no answer.
        using var proxy = new RelayProxy(host, port, opening: first =>
            // A cancel request: its length of 16 and the code 80877102.
            first.StartsWith((ReadOnlySpan<byte>)[0, 0, 0, 16, 4, 210, 22, 46]) ? Opening.Lost
            : Interlocked.Increment(ref startups) == 1 ? Opening.Unanswered : Opening.Passed);
        var runs = db.Add(t + "slow", "postgres", Through("postgres", proxy)).Id;
        db.ConsoleLimit = TimeSpan.FromSeconds(1);

        var result = await Run(runs, $"select pg_sleep(14); delete from {t}");
        db.ConsoleLimit = TimeSpan.FromSeconds(60);
        db.Remove(runs);

        Assert.Equal("The database did not answer in time.", result.Error);
        // Long enough for what is left of the script to run, if the server went on with it.
        await Task.Delay(TimeSpan.FromSeconds(14));
        Assert.Equal(3, await Rows(id));
    }

    // Behind a pooler, what the stop leaves set on its server connection reaches whoever is lent it next.
    [ServerFact("PG_TEST_POSTGRES")]
    public async Task PostgreSql_leaves_no_setting_on_the_connection_it_stops_from()
    {
        var id = await Server("postgres");
        var (login, role, password) = ($"{t}_login", $"{t}_app", Guid.NewGuid().ToString("N"));
        foreach (var sql in new[]
        {
            $"create role {role}", $"create role {login} login password '{password}'",
            $"grant {role} to {login}", $"alter role {login} set role = {role}",
        })
            Assert.Null((await Run(id, sql)).Error);
        try
        {
            var (host, port) = Address("postgres");
            using var proxy = new RelayProxy(host, port, pools: true);
            var runs = db.Add(t + "pooled", "postgres", Through("postgres", proxy, login, password)).Id;
            db.ConsoleLimit = TimeSpan.FromSeconds(1);
            var result = await Run(runs, "select pg_sleep(4)");
            db.ConsoleLimit = TimeSpan.FromSeconds(60);
            db.Remove(runs);

            Assert.Equal("The database did not answer in time.", result.Error);
            Assert.Equal(role, await proxy.AskAsTheNextClient("select current_user").WaitAsync(TimeSpan.FromSeconds(10)));
        }
        finally
        {
            await Run(id, $"drop role {login}");
            await Run(id, $"drop role {role}");
        }
    }

    // Cancelled before the server has the statement, a driver can lose the cancel.
    async Task StopsFromTheStart(string provider, string script)
    {
        var id = await Server(provider);

        for (var i = 0; i < 100; i++)
        {
            using var givenUp = new CancellationTokenSource(TimeSpan.FromMilliseconds(i % 25));
            await Run(id, script.Replace("{t}", t), givenUp.Token);
        }

        await Task.Delay(TimeSpan.FromSeconds(2));
        Assert.Equal(3, await Rows(id));
    }

    [ServerFact("PG_TEST_POSTGRES")]
    public Task PostgreSql_stops_a_script_given_up_on_at_once() => StopsFromTheStart("postgres", "select pg_sleep(1); delete from {t}");

    [ServerFact("PG_TEST_MYSQL")]
    public Task MySql_stops_a_script_given_up_on_at_once() => StopsFromTheStart("mysql", "select sleep(1); delete from {t}");

    [ServerFact("PG_TEST_SQLSERVER")]
    public Task SqlServer_stops_a_script_given_up_on_at_once() => StopsFromTheStart("sqlserver", "waitfor delay '00:00:01'; delete from {t}");

    // ── MySQL's Explain and Benchmark behind the same proxies ──

    const string Unended = Unanswered + " Its session could not be safely ended, so the query may still be running on the server.";

    static async Task<object?> Scalar(MySqlConnector.MySqlConnection conn, string sql)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return await cmd.ExecuteScalarAsync();
    }

    // An EXPLAIN waits behind a write lock on its table, for as long as this connection is open.
    async Task<MySqlConnector.MySqlConnection> Locked()
    {
        var holder = await Victim();
        await Scalar(holder, $"lock tables {t} write");
        return holder;
    }

    /// <summary>How many sessions are in an EXPLAIN of the table.</summary>
    async Task<long> Explaining()
    {
        await using var conn = await Victim();
        return Convert.ToInt64(await Scalar(conn, $"select count(*) from information_schema.processlist where info like 'EXPLAIN%{t}%'"));
    }

    [ServerFact("PG_TEST_MYSQL")]
    public async Task MySql_explain_still_ends_on_a_direct_server()
    {
        var id = await Server("mysql");
        await using var holder = await Locked();
        db.PlanTimeout = TimeSpan.FromSeconds(1);

        var error = await Assert.ThrowsAsync<ApiException>(() => db.ExplainConsoleAsync(id, $"select * from {t}", CancellationToken.None));

        Assert.Equal(Unanswered, error.Message);
        await Task.Delay(TimeSpan.FromSeconds(1));
        Assert.Equal(0, await Explaining());
    }

    [ServerTheory("PG_TEST_MYSQL")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MySql_explain_ends_its_own_session_behind_a_proxy_that_renumbers(bool givesUp)
    {
        await Server("mysql");
        var (host, port) = Address("mysql");
        await using var holder = await Locked();
        await using var victim = await Victim();
        var number = victim.ServerThread;
        var kills = new Kills();
        using var proxy = new RelayProxy(host, port, bytes => Renumber(bytes.Span, number), swallows: said => { kills.Hear(said); return false; });
        var proxied = db.Add(t + "proxied", "mysql", Through("mysql", proxy)).Id;
        if (!givesUp) db.PlanTimeout = TimeSpan.FromSeconds(2);
        using var givenUp = new CancellationTokenSource();
        if (givesUp) givenUp.CancelAfter(TimeSpan.FromSeconds(2));
        var untouched = Sleep(victim, 5);

        var explains = db.ExplainConsoleAsync(proxied, $"select * from {t}", givenUp.Token);
        if (givesUp) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => explains);
        else Assert.Equal(Unanswered, (await Assert.ThrowsAsync<ApiException>(() => explains)).Message);
        db.Remove(proxied);

        Assert.True(proxy.Changed, "Explain was not given the other session's number.");
        Assert.Equal(0, await untouched);
        await Task.Delay(TimeSpan.FromSeconds(1));
        Assert.Equal(0, await Explaining());
        Assert.DoesNotContain(kills.All, kill => kill.Contains($" {number}"));
        Assert.NotEmpty(kills.All);
    }

    [ServerFact("PG_TEST_MYSQL")]
    public async Task MySql_explain_sends_no_kill_and_says_so_when_its_session_cannot_be_proven()
    {
        await Server("mysql");
        var (host, port) = Address("mysql");
        await using var holder = await Locked();
        var kills = new Kills();
        var asked = 0;
        using var proxy = new RelayProxy(host, port, swallows: said =>
        {
            kills.Hear(said);
            // The first to ask which server this is, is Explain itself.
            if (said.IndexOf("concat_ws"u8) >= 0 && Interlocked.Increment(ref asked) > 1) AskedOfAnotherServer(said);
            return false;
        });
        var proxied = db.Add(t + "proxied", "mysql", Through("mysql", proxy)).Id;
        db.PlanTimeout = TimeSpan.FromSeconds(1);
        var clock = System.Diagnostics.Stopwatch.StartNew();

        var error = await Assert.ThrowsAsync<ApiException>(() => db.ExplainConsoleAsync(proxied, $"select * from {t}", CancellationToken.None));

        Assert.Equal(Unended, error.Message);
        Assert.InRange(clock.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(10));
        db.Remove(proxied);
        // A driver sends its cancel some seconds after the stop.
        await Task.Delay(TimeSpan.FromSeconds(8));
        Assert.Empty(kills.All);
    }

    // Out of the benchmark's time, or one statement out of its own.
    [ServerTheory("PG_TEST_MYSQL")]
    [InlineData(2, 55)]
    [InlineData(60, 2)]
    public async Task MySql_benchmark_ends_its_own_session_behind_a_proxy_that_renumbers(int limit, int statement)
    {
        await Server("mysql");
        var (host, port) = Address("mysql");
        await using var victim = await Victim();
        var number = victim.ServerThread;
        var kills = new Kills();
        using var proxy = new RelayProxy(host, port, bytes => Renumber(bytes.Span, number), swallows: said => { kills.Hear(said); return false; });
        var proxied = db.Add(t + "proxied", "mysql", Through("mysql", proxy)).Id;
        (db.BenchmarkLimit, db.BenchmarkStatementTimeout) = (TimeSpan.FromSeconds(limit), TimeSpan.FromSeconds(statement));
        var untouched = Sleep(victim, 5);

        var result = await db.BenchmarkAsync(proxied, "select 1; select sleep(4)", CancellationToken.None);
        db.Remove(proxied);

        Assert.True(proxy.Changed, "Benchmark was not given the other session's number.");
        Assert.True(result.TimedOut);
        Assert.Null(result.Notice);
        Assert.Equal(1, result.Queries[0].Rows);
        Assert.Equal(0, await untouched);
        Assert.DoesNotContain(kills.All, kill => kill.Contains($" {number}"));
        Assert.StartsWith("kill ", Assert.Single(kills.All));
    }

    [ServerTheory("PG_TEST_MYSQL")]
    [InlineData(2, 55)]
    [InlineData(60, 2)]
    public async Task MySql_benchmark_sends_no_kill_and_says_so_when_its_session_cannot_be_proven(int limit, int statement)
    {
        await Server("mysql");
        var (host, port) = Address("mysql");
        var kills = new Kills();
        var running = 0;
        using var proxy = new RelayProxy(host, port, swallows: said =>
        {
            kills.Hear(said);
            // Once the slow query is being run, not only explained, no connection reaches the same server again.
            if (said.IndexOf("READ ONLY"u8) >= 0) Interlocked.Increment(ref running);
            if (said.IndexOf("concat_ws"u8) >= 0 && Volatile.Read(ref running) >= 3) AskedOfAnotherServer(said);
            return false;
        });
        var proxied = db.Add(t + "proxied", "mysql", Through("mysql", proxy)).Id;
        (db.BenchmarkLimit, db.BenchmarkStatementTimeout) = (TimeSpan.FromSeconds(limit), TimeSpan.FromSeconds(statement));

        var result = await db.BenchmarkAsync(proxied, "select 1; select sleep(9)", CancellationToken.None);
        db.Remove(proxied);

        Assert.True(result.TimedOut);
        Assert.Equal("Its session could not be safely ended, so the query may still be running on the server.", result.Notice);
        Assert.Equal(1, result.Queries[0].Rows);
        await Task.Delay(TimeSpan.FromSeconds(8));
        Assert.Empty(kills.All);
    }

    // A statement the stop ended has no time of its own to report.
    [ServerTheory("PG_TEST_MYSQL")]
    [InlineData(2, 55)]
    [InlineData(60, 2)]
    public async Task MySql_benchmark_does_not_time_the_statement_it_stopped(int limit, int statement)
    {
        var id = await Server("mysql");
        (db.BenchmarkLimit, db.BenchmarkStatementTimeout) = (TimeSpan.FromSeconds(limit), TimeSpan.FromSeconds(statement));

        var result = await db.BenchmarkAsync(id, "select 1; select sleep(9)", CancellationToken.None);

        Assert.True(result.TimedOut);
        Assert.Null(result.Notice);
        Assert.Equal(0, result.Queries[1].Runs);
        Assert.Null(result.Queries[1].Rows);
    }

    // The driver's time limit can pass while rows are being read, not only before the first one.
    [ServerFact("PG_TEST_MYSQL")]
    public async Task MySql_benchmark_says_so_when_a_statement_times_out_between_its_rows()
    {
        await Server("mysql");
        var (host, port) = Address("mysql");
        var kills = new Kills();
        var away = false;
        using var proxy = new RelayProxy(host, port, swallows: said =>
        {
            kills.Hear(said);
            // Once the query is run, not only explained, no new connection reaches the same server.
            if (Volatile.Read(ref away)) AskedOfAnotherServer(said);
            if (said.IndexOf("sleep"u8) >= 0 && said.IndexOf("EXPLAIN"u8) < 0) Volatile.Write(ref away, true);
            return false;
        });
        var proxied = db.Add(t + "proxied", "mysql", Through("mysql", proxy)).Id;
        db.BenchmarkStatementTimeout = TimeSpan.FromSeconds(2);

        var result = await db.BenchmarkAsync(proxied,
            "select 1; select repeat('x', 60000), sleep(if(n = 1, 0, 8)) from (select 1 n union all select 2) x", CancellationToken.None);
        db.Remove(proxied);

        Assert.True(result.TimedOut);
        Assert.Equal("Its session could not be safely ended, so the query may still be running on the server.", result.Notice);
        Assert.Empty(kills.All);
    }

    // ── MySQL's schema behind the same proxies ──

    const string Tables = "information_schema.tables";
    const string Keys = "key_column_usage";

    // Makes one of the schema's statements slow, in place so that its packet keeps its length.
    static void Slow(Span<byte> said, string statement)
    {
        if (said.IndexOf(Encoding.ASCII.GetBytes(statement)) < 0) return;
        var column = statement == Tables ? "table_type"u8 : "column_name"u8;
        var slow = said.Slice(said.IndexOf(column), column.Length);
        slow.Fill((byte)' ');
        "sleep(9)"u8.CopyTo(slow);
    }

    /// <summary>How many sessions are in a slowed statement of the schema.</summary>
    static async Task<long> ReadingTheSchema()
    {
        await using var conn = await Victim();
        return Convert.ToInt64(await Scalar(conn,
            "select count(*) from information_schema.processlist where info like 'select table%sleep(9)%information_schema%'"));
    }

    [ServerFact("PG_TEST_MYSQL")]
    public async Task MySql_schema_lists_tables_columns_and_keys()
    {
        var id = await Server("mysql");

        var table = Assert.Single(await db.SchemaAsync(id, CancellationToken.None), found => found.Name == t);

        var column = Assert.Single(table.Columns);
        Assert.Equal(("id", true), (column.Name, column.Pk));
    }

    // The page was left while the schema was still being read.
    [ServerTheory("PG_TEST_MYSQL")]
    [InlineData(Tables)]
    [InlineData(Keys)]
    public async Task MySql_schema_given_up_on_ends_its_own_session(string statement)
    {
        await Server("mysql");
        var (host, port) = Address("mysql");
        await using var victim = await Victim();
        var number = victim.ServerThread;
        var kills = new Kills();
        using var proxy = new RelayProxy(host, port, bytes => Renumber(bytes.Span, number),
            swallows: said => { kills.Hear(said); Slow(said, statement); return false; });
        var proxied = db.Add(t + "proxied", "mysql", Through("mysql", proxy)).Id;
        using var givenUp = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var untouched = Sleep(victim, 5);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => db.SchemaAsync(proxied, givenUp.Token));
        db.Remove(proxied);

        Assert.True(proxy.Changed, "The schema was not given the other session's number.");
        Assert.Equal(0, await untouched);
        await Task.Delay(TimeSpan.FromSeconds(1));
        Assert.Equal(0, await ReadingTheSchema());
        Assert.DoesNotContain(kills.All, kill => kill.Contains($" {number}"));
        Assert.StartsWith("kill ", Assert.Single(kills.All));
    }

    [ServerTheory("PG_TEST_MYSQL")]
    [InlineData(Tables)]
    [InlineData(Keys)]
    public async Task MySql_schema_ends_its_own_session_past_the_drivers_time_limit(string statement)
    {
        await Server("mysql");
        var (host, port) = Address("mysql");
        await using var victim = await Victim();
        var number = victim.ServerThread;
        var kills = new Kills();
        using var proxy = new RelayProxy(host, port, bytes => Renumber(bytes.Span, number),
            swallows: said => { kills.Hear(said); Slow(said, statement); return false; });
        var proxied = db.Add(t + "proxied", "mysql", Through("mysql", proxy) + ";Default Command Timeout=2").Id;
        var untouched = Sleep(victim, 5);

        var error = await Assert.ThrowsAsync<ApiException>(() => db.SchemaAsync(proxied, CancellationToken.None));
        db.Remove(proxied);

        Assert.Equal(Unanswered, error.Message);
        Assert.Equal(0, await untouched);
        await Task.Delay(TimeSpan.FromSeconds(1));
        Assert.Equal(0, await ReadingTheSchema());
        Assert.DoesNotContain(kills.All, kill => kill.Contains($" {number}"));
        Assert.StartsWith("kill ", Assert.Single(kills.All));
    }

    [ServerTheory("PG_TEST_MYSQL")]
    [InlineData(Tables)]
    [InlineData(Keys)]
    public async Task MySql_schema_sends_no_kill_and_says_so_when_its_session_cannot_be_proven(string statement)
    {
        await Server("mysql");
        var (host, port) = Address("mysql");
        var kills = new Kills();
        var asked = 0;
        using var proxy = new RelayProxy(host, port, swallows: said =>
        {
            kills.Hear(said);
            Slow(said, statement);
            // The first to ask which server this is, is the schema itself.
            if (said.IndexOf("concat_ws"u8) >= 0 && Interlocked.Increment(ref asked) > 1) AskedOfAnotherServer(said);
            return false;
        });
        var proxied = db.Add(t + "proxied", "mysql", Through("mysql", proxy) + ";Default Command Timeout=2").Id;

        var error = await Assert.ThrowsAsync<ApiException>(() => db.SchemaAsync(proxied, CancellationToken.None));
        db.Remove(proxied);

        Assert.Equal(Unended, error.Message);
        // A driver sends its cancel some seconds after giving up.
        await Task.Delay(TimeSpan.FromSeconds(8));
        Assert.Empty(kills.All);
        await EndSchemaReads(); // what is left running here would be counted by the next test
    }

    static async Task EndSchemaReads()
    {
        await using var conn = await Victim();
        var left = new List<long>();
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "select id from information_schema.processlist where info like 'select table%sleep(9)%information_schema%'";
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync()) left.Add(Convert.ToInt64(reader.GetValue(0)));
        }
        foreach (var session in left) await Scalar(conn, $"kill {session}");
    }

    // Given up on between two statements, while the connection is still open.
    [ServerFact("PG_TEST_MYSQL")]
    public async Task MySql_schema_given_up_on_before_its_keys_is_not_returned_without_them()
    {
        await Server("mysql");
        var (host, port) = Address("mysql");
        using var givenUp = new CancellationTokenSource();
        using var proxy = new RelayProxy(host, port, bytes =>
        {
            // The answer that lists the columns.
            if (bytes.Span.IndexOf("IS_NULLABLE"u8) < 0) return false;
            givenUp.Cancel();
            return true;
        });
        var proxied = db.Add(t + "proxied", "mysql", Through("mysql", proxy)).Id;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => db.SchemaAsync(proxied, givenUp.Token));
        db.Remove(proxied);

        Assert.True(proxy.Changed);
    }

    [ServerFact("PG_TEST_MYSQL")]
    public async Task MySql_schema_is_listed_when_its_connection_is_lost_at_the_keys()
    {
        await Server("mysql");
        var (host, port) = Address("mysql");
        RelayProxy? cutter = null;
        using var proxy = cutter = new RelayProxy(host, port, swallows: said =>
        {
            if (said.IndexOf("key_column_usage"u8) < 0) return false;
            cutter!.CutTheFirst();
            return true;
        });
        var proxied = db.Add(t + "proxied", "mysql", Through("mysql", proxy)).Id;

        var table = Assert.Single(await db.SchemaAsync(proxied, CancellationToken.None), found => found.Name == t);
        db.Remove(proxied);

        Assert.False(Assert.Single(table.Columns).Pk);
    }

    // ── MySQL's connection test behind the same proxies ──

    // The server never gets the test's statement, so its answer never comes.
    static bool Unheard(Span<byte> said) => said.EndsWith("select 1"u8);

    [ServerFact("PG_TEST_MYSQL")]
    public async Task MySql_connection_test_answers_with_the_version_or_why_not()
    {
        var cs = Environment.GetEnvironmentVariable(Variable("mysql"))!;
        var wrong = new MySqlConnector.MySqlConnectionStringBuilder(cs) { Password = "not-the-password" }.ConnectionString;

        var right = await db.TestRawAsync("mysql", cs, CancellationToken.None);
        var refused = await db.TestRawAsync("mysql", wrong, CancellationToken.None);

        Assert.True(right.Ok, right.Error);
        Assert.False(string.IsNullOrEmpty(right.Version));
        Assert.False(refused.Ok);
        Assert.Contains("Access denied", refused.Error);
    }

    // The page was left, or the test ran out of its own time.
    [ServerTheory("PG_TEST_MYSQL")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MySql_connection_test_given_up_on_ends_its_own_session(bool left)
    {
        var (host, port) = Address("mysql");
        await using var victim = await Victim();
        var number = victim.ServerThread;
        var kills = new Kills();
        using var proxy = new RelayProxy(host, port, bytes => Renumber(bytes.Span, number),
            swallows: said => { kills.Hear(said); return Unheard(said); });
        using var givenUp = new CancellationTokenSource();
        if (left) givenUp.CancelAfter(TimeSpan.FromSeconds(2));
        var untouched = Sleep(victim, left ? 5 : 15);

        var test = await db.TestRawAsync("mysql", Through("mysql", proxy), givenUp.Token);

        Assert.True(proxy.Changed, "The test was not given the other session's number.");
        Assert.False(test.Ok);
        if (!left) Assert.Equal(Unanswered, test.Error);
        Assert.Equal(0, await untouched);
        Assert.DoesNotContain(kills.All, kill => kill.Contains($" {number}"));
        Assert.StartsWith("kill ", Assert.Single(kills.All));
    }

    [ServerFact("PG_TEST_MYSQL")]
    public async Task MySql_connection_test_ends_its_own_session_past_the_drivers_time_limit()
    {
        var (host, port) = Address("mysql");
        await using var victim = await Victim();
        var number = victim.ServerThread;
        var kills = new Kills();
        using var proxy = new RelayProxy(host, port, bytes => Renumber(bytes.Span, number),
            swallows: said => { kills.Hear(said); return Unheard(said); });
        var untouched = Sleep(victim, 5);

        var test = await db.TestRawAsync("mysql", Through("mysql", proxy) + ";Default Command Timeout=2", CancellationToken.None);

        Assert.Equal((false, Unanswered), (test.Ok, test.Error));
        Assert.Equal(0, await untouched);
        Assert.DoesNotContain(kills.All, kill => kill.Contains($" {number}"));
        Assert.StartsWith("kill ", Assert.Single(kills.All));
    }

    [ServerFact("PG_TEST_MYSQL")]
    public async Task MySql_connection_test_sends_no_kill_and_says_so_when_its_session_cannot_be_proven()
    {
        var (host, port) = Address("mysql");
        var kills = new Kills();
        var asked = 0;
        using var proxy = new RelayProxy(host, port, swallows: said =>
        {
            kills.Hear(said);
            // The first to ask which server this is, is the test itself.
            if (said.IndexOf("concat_ws"u8) >= 0 && Interlocked.Increment(ref asked) > 1) AskedOfAnotherServer(said);
            return Unheard(said);
        });

        var test = await db.TestRawAsync("mysql", Through("mysql", proxy) + ";Default Command Timeout=2", CancellationToken.None);

        Assert.Equal((false, Unended), (test.Ok, test.Error));
        // A driver sends its cancel some seconds after giving up.
        await Task.Delay(TimeSpan.FromSeconds(8));
        Assert.Empty(kills.All);
    }

    // Stuck before its session is named: there is nothing to end, and no "kill" is sent.
    [ServerFact("PG_TEST_MYSQL")]
    public async Task MySql_connection_test_sends_no_kill_when_the_server_hangs_before_naming_the_session()
    {
        var (host, port) = Address("mysql");
        var kills = new Kills();
        using var proxy = new RelayProxy(host, port, swallows: said =>
        {
            kills.Hear(said);
            return said.IndexOf("connection_id"u8) >= 0;
        });

        var test = await db.TestRawAsync("mysql", Through("mysql", proxy), CancellationToken.None);

        Assert.Equal((false, Unanswered), (test.Ok, test.Error));
        // A driver sends its cancel some seconds after giving up.
        await Task.Delay(TimeSpan.FromSeconds(8));
        Assert.Empty(kills.All);
    }
}

public sealed class ServerTheoryAttribute : TheoryAttribute
{
    public ServerTheoryAttribute(string variable)
    {
        if (Environment.GetEnvironmentVariable(variable) is null) Skip = $"Set {variable} to run against a server.";
    }
}

/// <summary>What a proxy does with a connection, told what the client says first.</summary>
enum Opening { Passed, Lost, Unanswered }

delegate Opening Opens(ReadOnlySpan<byte> first);

/// <summary>Whether a proxy drops what a client says, instead of passing it on. It can change what is passed on.</summary>
delegate bool Swallows(Span<byte> said);

/// <summary>
/// Passes connections through to a server. It can change what the server says on the first one, and it can pool the
/// PostgreSQL connections after it: a client that says goodbye leaves its server connection open for the next.
/// </summary>
sealed class RelayProxy : IDisposable
{
    static readonly byte[] Goodbye = [(byte)'X', 0, 0, 0, 4];

    readonly TcpListener listener = new(IPAddress.Loopback, 0);
    readonly ConcurrentBag<TcpClient> clients = [];
    readonly TaskCompletionSource<NetworkStream> left = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly Channel<byte[]> answers = Channel.CreateUnbounded<byte[]>();
    readonly Func<Memory<byte>, bool>? change;
    readonly Opens? opening;
    readonly Swallows? swallows;
    readonly Func<bool>? refuses;
    readonly bool pools;

    public RelayProxy(string host, int port, Func<Memory<byte>, bool>? change = null, bool pools = false, Opens? opening = null,
        Swallows? swallows = null, Func<bool>? refuses = null)
    {
        (this.change, this.pools, this.opening, this.swallows, this.refuses) = (change, pools, opening, swallows, refuses);
        listener.Start();
        _ = Accept(host, port);
    }

    public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;

    int busy;
    TcpClient? theFirst;

    public void CutTheFirst() => theFirst?.Dispose();

    /// <summary>How many connections after the first a client has open.</summary>
    public int Busy => Volatile.Read(ref busy);

    /// <summary>Whether what the server said has been changed.</summary>
    public bool Changed { get; private set; }

    async Task Accept(string host, int port)
    {
        for (var number = 0; ; number++)
        {
            var client = await listener.AcceptTcpClientAsync();
            clients.Add(client);
            if (number == 0) theFirst = client;
            _ = Open(client, host, port, first: number == 0);
        }
    }

    // A client of the first connection waits for the server to speak first (MySQL), so only later ones are asked.
    async Task Open(TcpClient client, string host, int port, bool first)
    {
        if (!first && refuses?.Invoke() == true) { client.Close(); return; }
        var said = Array.Empty<byte>();
        if (opening is not null && !first)
        {
            var buffer = new byte[8192];
            said = buffer[..await client.GetStream().ReadAsync(buffer)];
            switch (opening(said))
            {
                case Opening.Lost: client.Close(); return;
                case Opening.Unanswered: return;
            }
        }
        var server = new TcpClient(host, port);
        clients.Add(server);
        await server.GetStream().WriteAsync(said);
        await Relay(client.GetStream(), server.GetStream(), first);
    }

    async Task Relay(NetworkStream client, NetworkStream server, bool first)
    {
        var lent = false;
        async Task Up()
        {
            var buffer = new byte[8192];
            if (!first) Interlocked.Increment(ref busy);
            while (await client.ReadAsync(buffer) is var read and > 0)
            {
                if (pools && !first && buffer.AsSpan(0, read).EndsWith(Goodbye))
                {
                    lent = true;
                    await server.WriteAsync(buffer.AsMemory(0, read - Goodbye.Length));
                    left.TrySetResult(server);
                }
                else if (swallows?.Invoke(buffer.AsSpan(0, read)) != true) await server.WriteAsync(buffer.AsMemory(0, read));
            }
            if (!first) Interlocked.Decrement(ref busy);
            if (!lent) server.Socket.Shutdown(SocketShutdown.Send);
        }
        async Task Down()
        {
            var buffer = new byte[8192];
            while (await server.ReadAsync(buffer) is var read and > 0)
            {
                if (first && !Changed && change is not null) Changed = change(buffer.AsMemory(0, read));
                if (lent) answers.Writer.TryWrite(buffer[..read]);
                else await client.WriteAsync(buffer.AsMemory(0, read));
            }
            // A cancel request is answered by the server closing: the driver waits for it.
            if (!lent) client.Socket.Shutdown(SocketShutdown.Send);
        }
        await Task.WhenAll(Up(), Down());
    }

    /// <summary>The first value of the query, asked on the server connection a client has left.</summary>
    public async Task<string> AskAsTheNextClient(string sql)
    {
        var server = await left.Task;
        var text = Encoding.UTF8.GetBytes(sql + "\0");
        var query = new byte[5 + text.Length];
        query[0] = (byte)'Q';
        BinaryPrimitives.WriteInt32BigEndian(query.AsSpan(1), 4 + text.Length);
        text.CopyTo(query, 5);
        await server.WriteAsync(query);

        // Messages are a type, a length and a body. A row is "D": the number of columns, then each with its length.
        var received = new List<byte>();
        string? value = null;
        for (var at = 0; ;)
        {
            var bytes = CollectionsMarshal.AsSpan(received);
            if (bytes.Length - at >= 5 && bytes.Length - at > BinaryPrimitives.ReadInt32BigEndian(bytes[(at + 1)..]))
            {
                if (bytes[at] == 'D') value = Encoding.UTF8.GetString(bytes.Slice(at + 11, BinaryPrimitives.ReadInt32BigEndian(bytes[(at + 7)..])));
                if (bytes[at] == 'Z') return value!;
                at += 1 + BinaryPrimitives.ReadInt32BigEndian(bytes[(at + 1)..]);
            }
            else received.AddRange(await answers.Reader.ReadAsync());
        }
    }

    public void Dispose()
    {
        listener.Stop();
        foreach (var client in clients) client.Dispose();
    }
}

/// <summary>Passes a connection through to a server until told to stall: from then on nothing gets an answer.</summary>
sealed class StallingProxy : IDisposable
{
    readonly TcpListener listener = new(IPAddress.Loopback, 0);
    readonly ConcurrentBag<TcpClient> clients = [];
    volatile bool stalled;

    public StallingProxy(string host, int port)
    {
        listener.Start();
        _ = Accept(host, port);
    }

    public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;

    public void Stall() => stalled = true;

    async Task Accept(string host, int port)
    {
        while (true)
        {
            var client = await listener.AcceptTcpClientAsync();
            clients.Add(client);
            if (stalled) continue;
            var server = new TcpClient(host, port);
            clients.Add(server);
            _ = Forward(client, server);
            _ = Forward(server, client);
        }
    }

    async Task Forward(TcpClient from, TcpClient to)
    {
        var buffer = new byte[8192];
        while (await from.GetStream().ReadAsync(buffer) is var read and > 0)
            if (!stalled) await to.GetStream().WriteAsync(buffer.AsMemory(0, read));
    }

    public void Dispose()
    {
        listener.Stop();
        foreach (var client in clients) client.Dispose();
    }
}
