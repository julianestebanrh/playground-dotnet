using Microsoft.Data.SqlClient;
using Playground.App.Core;
using Playground.App.Services;
using Xunit;

namespace Playground.Tests;

/// <summary>
/// Explain and Benchmark on SQL Server, which has no read-only transaction and needs no ';' between statements: what is
/// not a single statement, or could change data, is refused before it runs.
/// </summary>
[Collection("dotnet root")] // with ExplainTests: each rewrites the saved connections, which are one file
public sealed class SqlServerPlanTests : IAsyncLifetime
{
    const string OnlyReads = "Benchmark only runs SELECT queries";
    const string OneStatement = "Only a single SELECT, INSERT, UPDATE or DELETE can be explained.";
    const string CouldChange = "Benchmark does not run a query that uses";

    readonly DbService db = new(new ProjectService(new SdkService(), new NuGetService())) { BenchmarkTime = TimeSpan.FromMilliseconds(100) };
    readonly string t = "plan_" + Guid.NewGuid().ToString("N")[..8];
    readonly List<string> saved = [];
    readonly List<string> drops = [];
    SqlConnection? server;

    static string? Variable => Environment.GetEnvironmentVariable("PG_TEST_SQLSERVER");

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var id in saved) db.Remove(id);
        if (server is null) return;
        foreach (var drop in Enumerable.Reverse(drops)) await Server(drop);
        await server.DisposeAsync();
    }

    string Saved(string connectionString)
    {
        var id = db.Add(t, "sqlserver", connectionString).Id;
        saved.Add(id);
        return id;
    }

    /// <summary>Nothing listens there: what is refused was refused before anything was sent to a server.</summary>
    string Nowhere() => Saved("Server=127.0.0.1,1;User ID=u;Password=p;Connect Timeout=1");

    async Task<object?> Server(string sql)
    {
        await using var cmd = server!.CreateCommand();
        cmd.CommandText = sql;
        return await cmd.ExecuteScalarAsync();
    }

    async Task Make(string sql, string drop)
    {
        await Server(sql);
        drops.Add(drop);
    }

    /// <summary>A saved connection to the server, with a table of the prices 1, 2, 3 and a sequence.</summary>
    async Task<string> Real()
    {
        server = new SqlConnection(Variable);
        await server.OpenAsync();
        await Make($"create table {t}(id int primary key, price int, name nvarchar(20))", $"drop table {t}");
        await Server($"insert into {t} values (1, 1, 'a'), (2, 2, 'b'), (3, 3, 'c')");
        await Make($"create sequence {t}_seq as int start with 1", $"drop sequence {t}_seq");
        return Saved(Variable!);
    }

    /// <summary>The rows, their prices and the sequence, which a rollback does not give back.</summary>
    async Task Unchanged()
    {
        Assert.Equal("3 6 1", await Server($"""
            select concat(count(*), ' ', sum(price), ' ',
                (select cast(current_value as int) from sys.sequences where name = '{t}_seq')) from {t}
            """));
        // Nothing else was made: a table by "into", say.
        Assert.Equal(1, await Server($"select count(*) from sys.tables where name like '{t}%'"));
    }

    async Task<QueryResult> Explain(string id, string sql) => await db.ExplainConsoleAsync(id, sql, CancellationToken.None);

    Task<BenchmarkResult> Bench(string id, string sql) => db.BenchmarkAsync(id, sql, CancellationToken.None);

    static string Text(QueryResult result) => string.Join("\n", Assert.Single(result.Sets).Rows.Select(r => r[0]));

    // ── refused by what is written, before anything is sent ──

    [Theory]
    [InlineData("select 1 delete from t")]
    [InlineData("select 1 commit")]
    [InlineData("select 1 commit delete from t")]
    [InlineData("select 1 rollback")]
    [InlineData("select 1 begin tran")]
    [InlineData("select * from t; delete from t")]
    [InlineData("delete from t")]
    [InlineData("with c as (select 1 n) update t set price = 1")]
    [InlineData("with c as (select 1 n) merge t using c on 1 = 1 when matched then delete;")]
    [InlineData("select * into t2 from t")]
    [InlineData("select next value for s")]
    [InlineData("select NEXT /* x */ VALUE\n FOR s")]
    [InlineData("select next\u0001value\u0001for s")]
    [InlineData("select 1 exec('delete from t')")]
    [InlineData("select 1 execute sp_who")]
    [InlineData("select 1 truncate table t")]
    [InlineData("select 1 drop table t")]
    [InlineData("select 1 use master")]
    [InlineData("select 1 set implicit_transactions on")]
    [InlineData("select 1 waitfor delay '00:00:05'")]
    [InlineData("select 1 kill 55")]
    [InlineData("select 1 shutdown with nowait")]
    [InlineData("select 1 dbcc freeproccache")]
    [InlineData("select 1 if 1 = 1 select 2")]
    [InlineData("select 1 end conversation 'x'")]
    // A number ends where a word can start: SQL Server reads each of these as a value and a second statement.
    [InlineData("select 1delete from t")]
    [InlineData("select 1edelete from t")]
    [InlineData("select $1delete from t")]
    [InlineData("select 0x1shutdown")]
    [InlineData("select 'a'delete from t")]
    // A carriage return alone ends a comment there.
    [InlineData("select 1 -- x\r delete from t")]
    [InlineData("select 1 /* /* */ */ delete from t")]
    public async Task Benchmark_refuses_what_is_not_a_read_before_sending_it(string sql)
    {
        var refused = await Assert.ThrowsAsync<ApiException>(() => Bench(Nowhere(), sql));

        Assert.Equal(400, refused.Status);
        Assert.StartsWith(OnlyReads, refused.Message);
    }

    [Theory]
    [InlineData("select open from t", "open")]
    [InlineData("select Use from t", "Use")]
    [InlineData("select 1 delete from t", "delete")]
    [InlineData("select 1 end\n conversation 'x'", "end conversation")]
    public async Task Benchmark_names_the_word_it_refuses_a_query_for(string sql, string word)
    {
        var refused = await Assert.ThrowsAsync<ApiException>(() => Bench(Nowhere(), sql));

        Assert.Equal(400, refused.Status);
        Assert.StartsWith($"{OnlyReads}, and SQL Server could read \"{word}\" here as part of another statement", refused.Message);
        Assert.DoesNotContain("INTO", refused.Message);
        // Only a single word can be quoted as a name.
        Assert.Equal(!word.Contains(' '), refused.Message.EndsWith($"quote it: [{word}]."));
    }

    [Theory]
    [InlineData("select next value for s")]
    [InlineData("select NEXT /* x */ VALUE\n FOR s")]
    public async Task Benchmark_says_that_it_does_not_move_a_sequence(string sql)
    {
        var refused = await Assert.ThrowsAsync<ApiException>(() => Bench(Nowhere(), sql));

        Assert.Equal(400, refused.Status);
        Assert.Equal($"{OnlyReads}, and \"next value for\" moves a sequence for good, which a rollback would not undo.", refused.Message);
    }

    [Theory]
    [InlineData("select * from openquery(other, 'delete from t')")]
    [InlineData("select * from openrowset('MSOLEDBSQL', 'x', 'delete from t') a")]
    [InlineData("select * from opendatasource('MSOLEDBSQL', 'x').d.dbo.t")]
    // Said first, when a word would refuse it too.
    [InlineData("select 1 delete from openquery(other, 'x')")]
    public async Task Benchmark_says_why_it_refuses_what_goes_to_another_server(string sql)
    {
        var refused = await Assert.ThrowsAsync<ApiException>(() => Bench(Nowhere(), sql));

        Assert.Equal(400, refused.Status);
        Assert.StartsWith("OPENQUERY, OPENROWSET and OPENDATASOURCE", refused.Message);
    }

    // Getting as far as failing to connect means the text was accepted.
    [Theory]
    [InlineData("select [delete], \"update\" from t where name in ('commit', 'exec')")]
    [InlineData("select 1 -- delete from t")]
    [InlineData("select updated_at, is_deleted, offset_set, execution from t")]
    [InlineData("select * from t order by id offset 0 rows fetch next 2 rows only")]
    [InlineData("select case when id = 1 then 2 end from t a inner merge join t b on a.id = b.id")]
    [InlineData("select * from t option (use hint ('DISABLE_BATCH_MODE_ADAPTIVE_JOINS'))")]
    public async Task Benchmark_accepts_a_read_that_only_looks_like_more(string sql)
    {
        var failed = await Assert.ThrowsAsync<ApiException>(() => Bench(Nowhere(), sql));

        Assert.DoesNotContain(OnlyReads, failed.Message);
    }

    [Theory]
    [InlineData("select 1; delete from t")]
    [InlineData("drop table t")]
    [InlineData("exec sp_who")]
    [InlineData("set showplan_xml off")]
    public async Task Explain_refuses_before_sending_it(string sql)
    {
        var refused = await Assert.ThrowsAsync<ApiException>(() => Explain(Nowhere(), sql));

        Assert.Equal(OneStatement, refused.Message);
    }

    [Theory]
    [InlineData("select * from openquery(other, 'delete from t')")]
    [InlineData("select * from OPENROWSET('MSOLEDBSQL', 'x', 'delete from t') a")]
    [InlineData("insert into opendatasource('MSOLEDBSQL', 'x').d.dbo.t values (1)")]
    public async Task Explain_asks_for_no_plan_of_what_sends_its_own_text_to_another_server(string sql)
    {
        var refused = await Assert.ThrowsAsync<ApiException>(() => Explain(Nowhere(), sql));

        Assert.StartsWith("OPENQUERY, OPENROWSET and OPENDATASOURCE", refused.Message);
    }

    // ── against a real server ──

    [ServerFact("PG_TEST_SQLSERVER")]
    public async Task A_plan_is_shown_without_running_the_statement()
    {
        var id = await Real();

        var plan = await Explain(id, $"-- by price\nselect * from {t} where price > 1 order by price;");

        Assert.Equal("QUERY PLAN", Assert.Single(Assert.Single(plan.Sets).Columns).Name);
        Assert.Contains($"Clustered Index Scan on {t}, index ", Text(plan));
        Assert.Contains("Sort by price", Text(plan));
        Assert.Contains("rows", Text(plan));
        foreach (var statement in (string[])[$"insert into {t} values (4, 4, 'd')", $"update {t} set price = 9",
            $"delete from {t}", $"with c as (select 1 n) delete from {t} where id in (select n from c)",
            $"select * into {t}_copy from {t}", $"select next value for {t}_seq", $"delete top (1) from {t}"])
            Assert.NotEmpty(Assert.Single((await Explain(id, statement)).Sets).Rows);
        Assert.Equal("SQL Server reports no steps for this statement.", Text(await Explain(id, "select 1")));
        await Unchanged();
    }

    [ServerFact("PG_TEST_SQLSERVER")]
    public async Task Explain_gives_the_warnings_of_the_other_databases()
    {
        var id = await Real();

        var warnings = (await Explain(id, $"select * from {t} where price = 2 order by name")).Warnings!;

        Assert.Contains(warnings, w => w.StartsWith($"Full scan of {t}:"));
        Assert.Contains(warnings, w => w.StartsWith("The rows are sorted by name "));
        Assert.Empty((await Explain(id, $"select * from {t} where id = 2")).Warnings!);
    }

    // The best row for each row of a table with no index to find it by: the server builds one, for this query alone.
    [ServerFact("PG_TEST_SQLSERVER")]
    public async Task Explain_warns_about_an_index_the_server_builds_for_one_query()
    {
        var id = await Real();
        await Make($"create table {t}_big(id int identity primary key, price int, name nchar(200))", $"drop table {t}_big");
        await Server($"insert into {t}_big(price, name) select top 5000 a.column_id, a.name from sys.all_columns a");

        var warnings = (await Explain(id, $"""
            select * from {t}_big a cross apply (select top 1 b.name from {t}_big b where b.price = a.price order by b.name) x
            """)).Warnings!;

        Assert.Contains(warnings, w => w.StartsWith($"A temporary index is built on {t}_big "));
        // A recursive query keeps its own rows in one, which no index of the person's would avoid.
        var recursive = (await Explain(id, "with r(n) as (select 1 union all select n + 1 from r where n < 10) select * from r")).Warnings!;
        Assert.DoesNotContain(recursive, w => w.StartsWith("A temporary index"));
    }

    // Only the server can tell that each of these is more than one statement.
    [ServerTheory("PG_TEST_SQLSERVER")]
    [InlineData("select 1 delete from {t}")]
    [InlineData("select 1 commit delete from {t}")]
    [InlineData("select 1 select 2")]
    [InlineData("delete from {t} delete from {t}")]
    [InlineData("select 1 set showplan_xml off delete from {t}")]
    public async Task Explain_takes_one_statement_and_runs_none(string sql)
    {
        var id = await Real();

        var refused = await Assert.ThrowsAsync<ApiException>(() => Explain(id, sql.Replace("{t}", t)));

        Assert.Equal(400, refused.Status);
        await Unchanged();
    }

    [ServerFact("PG_TEST_SQLSERVER")]
    public async Task Selects_are_timed_with_the_warnings_of_their_plans()
    {
        var id = await Real();

        var result = await Bench(id, $"select * from {t} where id = 2; with c as (select * from {t} where price > 1) select * from c;");

        Assert.Equal([1, 2], result.Queries.Select(q => q.Rows!.Value));
        Assert.All(result.Queries, q => Assert.True(q.Runs > 0 && q.MedianMs > 0));
        Assert.Empty(result.Queries[0].Warnings);
        Assert.StartsWith($"Full scan of {t}:", Assert.Single(result.Queries[1].Warnings));
        Assert.Contains("Clustered Index Seek", result.Queries[0].Plan);
        await Unchanged();
    }

    [ServerTheory("PG_TEST_SQLSERVER")]
    [InlineData("select 1", 1)]
    // The comment ends at the carriage return, and what follows it is part of the query.
    [InlineData("select * from {t} -- one\r where id = 1", 1)]
    [InlineData("select hierarchyid::GetRoot(), cast(1e35 as decimal(38, 0)), cast(null as geography)", 1)]
    [InlineData("select * from {t} for xml path", 1)]
    [InlineData("select * from {t} for json auto", 1)]
    public async Task Whatever_a_select_returns_is_read(string sql, int rows)
    {
        var id = await Real();

        Assert.Equal(rows, Assert.Single((await Bench(id, sql.Replace("{t}", t))).Queries).Rows);
    }

    // The words let these by: the server's plan is what shows they are more than one statement.
    [ServerTheory("PG_TEST_SQLSERVER")]
    [InlineData("select 1 select 2")]
    [InlineData("select * from {t} select * from {t}")]
    public async Task Benchmark_runs_only_what_the_server_says_is_one_select(string sql)
    {
        var id = await Real();
        var ran = false;
        db.BeforeFirstRun = _ => ran = true;

        var refused = await Assert.ThrowsAsync<ApiException>(() => Bench(id, $"select 1; {sql.Replace("{t}", t)}"));

        Assert.StartsWith(OnlyReads, refused.Message);
        Assert.False(ran);
        await Unchanged();
    }

    // Nothing in the query says so: the plan does, of what a view or a function does.
    [ServerFact("PG_TEST_SQLSERVER")]
    public async Task Benchmark_runs_no_function_that_calls_a_procedure()
    {
        var id = await Real();
        await Make($"create function {t}_proc() returns int as begin declare @r int; exec @r = master.dbo.xp_msver; return @r end",
            $"drop function {t}_proc");

        var refused = await Assert.ThrowsAsync<ApiException>(() => Bench(id, $"select dbo.{t}_proc()"));

        Assert.StartsWith(CouldChange, refused.Message);
    }

    // Through a linked server that leads back to this one, which is removed again.
    [ServerFact("PG_TEST_SQLSERVER")]
    public async Task Benchmark_runs_nothing_that_reaches_a_linked_server()
    {
        var id = await Real();
        var login = new SqlConnectionStringBuilder(Variable);
        static string Quoted(string s) => s.Replace("'", "''");
        await Make($"exec sp_addlinkedserver @server = N'{t}_far', @srvproduct = N'', @provider = N'MSOLEDBSQL', @datasrc = N'localhost'",
            $"exec sp_dropserver '{t}_far', 'droplogins'");
        await Server($"exec sp_addlinkedsrvlogin @rmtsrvname = N'{t}_far', @useself = 'false', @rmtuser = N'{Quoted(login.UserID)}', @rmtpassword = N'{Quoted(login.Password)}'");
        await Make($"create view {t}_view as select * from openquery({t}_far, 'select 1 as one')", $"drop view {t}_view");
        await Make($"create synonym {t}_other for {t}_far.master.sys.objects", $"drop synonym {t}_other");

        foreach (var sql in (string[])[$"select * from {t}_view", $"select top 1 * from {t}_other"])
            Assert.StartsWith(CouldChange, (await Assert.ThrowsAsync<ApiException>(() => Bench(id, sql))).Message);
    }

    // The plan lists an encrypted function with no statements, so what it calls cannot be seen: it is not run.
    [ServerTheory("PG_TEST_SQLSERVER")]
    [InlineData("returns int with encryption as begin declare @r int; exec @r = master.dbo.xp_msver; return @r end", "select dbo.{f}()")]
    [InlineData("returns @o table(a int) with encryption as begin declare @r int; exec @r = master.dbo.xp_msver; insert @o values(@r); return end",
        "select * from dbo.{f}()")]
    public async Task Benchmark_runs_no_function_whose_body_the_plan_does_not_show(string body, string sql)
    {
        var id = await Real();
        await Make($"create function {t}_hidden() {body}", $"drop function {t}_hidden");
        var ran = false;
        db.BeforeFirstRun = _ => ran = true;

        var refused = await Assert.ThrowsAsync<ApiException>(() => Bench(id, sql.Replace("{f}", $"{t}_hidden")));

        Assert.StartsWith(CouldChange, refused.Message);
        Assert.False(ran);
    }

    // The plan lists the inner call of a recursive function as empty too: its body is shown by the outer one.
    [ServerFact("PG_TEST_SQLSERVER")]
    public async Task Benchmark_runs_the_functions_whose_plans_only_read()
    {
        var id = await Real();
        await Make($"create function {t}_rec(@n int) returns int with inline = off as begin declare @r int = 0; if @n > 0 set @r = dbo.{t}_rec(@n - 1); return @r end",
            $"drop function {t}_rec");
        await Make($"create function {t}_rows() returns @o table(a int) as begin insert @o select id from {t}; return end", $"drop function {t}_rows");

        var result = await Bench(id, $"""
            select dbo.{t}_rec(3); select * from dbo.{t}_rows() a cross join dbo.{t}_rows() b;
            select * from sys.fn_listextendedproperty(null, null, null, null, null, null, null);
            select geometry::Point(1, 1, 0).STAsText(), string_agg(name, ',') from {t}
            """);

        Assert.Equal([1, 9, 0, 1], result.Queries.Select(q => q.Rows!.Value));
    }

    // A plan does not show every call into CLR code, so nothing is benchmarked where that code can run.
    [ServerFact("PG_TEST_SQLSERVER_CLR")] // a server with "clr enabled" set to 1
    public async Task Benchmark_runs_nothing_on_a_server_where_CLR_code_can_run()
    {
        var id = Saved(Environment.GetEnvironmentVariable("PG_TEST_SQLSERVER_CLR")!);
        var ran = false;
        db.BeforeFirstRun = _ => ran = true;

        var refused = await Assert.ThrowsAsync<ApiException>(() => Bench(id, "select 1"));

        Assert.Equal(400, refused.Status);
        Assert.StartsWith("Benchmark is not available on a SQL Server with \"clr enabled\"", refused.Message);
        Assert.False(ran);
        Assert.Equal("SQL Server reports no steps for this statement.", Text(await Explain(id, "select 1"))); // Explain runs nothing
    }

    [ServerFact("PG_TEST_SQLSERVER")]
    public async Task A_query_the_server_rejects_says_why()
    {
        var id = await Real();

        Assert.Contains("no_such_table", (await Assert.ThrowsAsync<ApiException>(() => Bench(id, "select * from no_such_table"))).Message);
        Assert.Contains("no_such_table", (await Assert.ThrowsAsync<ApiException>(() => Explain(id, "select * from no_such_table"))).Message);
    }

    // Every column's name against every pair of others: it outlasts any limit here. (A bare count of the cross join is
    // answered at once, by multiplying the counts.)
    const string Runaway = "select count_big(*) from sys.all_columns a, sys.all_columns b, sys.all_columns c where a.name + b.name + c.name = 'x'";

    [ServerFact("PG_TEST_SQLSERVER")]
    public async Task A_benchmark_out_of_time_keeps_what_it_measured()
    {
        var id = await Real();
        db.BenchmarkLimit = TimeSpan.FromSeconds(5);

        var result = await Bench(id, $"select * from {t}; {Runaway}").WaitAsync(TimeSpan.FromSeconds(30));

        Assert.True(result.TimedOut);
        Assert.Equal((3, null), (result.Queries[0].Rows, result.Queries[1].Rows));
    }

    [ServerFact("PG_TEST_SQLSERVER")]
    public async Task A_benchmark_the_person_gives_up_on_stops()
    {
        var id = await Real();
        using var givenUp = new CancellationTokenSource(TimeSpan.FromSeconds(3));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => db.BenchmarkAsync(id, Runaway, givenUp.Token).WaitAsync(TimeSpan.FromSeconds(30)));

        // Its query is gone from the server too, not only the wait for it.
        for (var i = 0; i < 100 && await Running() > 0; i++) await Task.Delay(100);
        Assert.Equal(0, await Running());

        async Task<int> Running() => (int)(await Server("""
            select count(*) from sys.dm_exec_requests r cross apply sys.dm_exec_sql_text(r.sql_handle) s
            where r.session_id <> @@spid and s.text like 'select count_big(*) from sys.all_columns%'
            """))!;
    }
}
