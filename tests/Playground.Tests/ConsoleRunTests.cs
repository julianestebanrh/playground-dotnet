using Microsoft.Data.Sqlite;
using Playground.App.Services;
using Xunit;

namespace Playground.Tests;

/// <summary>What Run in the SQL console says about the rows a script changed.</summary>
[Collection("dotnet root")] // with ExplainTests: each rewrites the saved connections, which are one file
public sealed class ConsoleRunTests : IDisposable
{
    readonly DbService db = new(new ProjectService(new SdkService(), new NuGetService()));
    readonly string file = Path.Combine(Path.GetTempPath(), $"run-{Guid.NewGuid():N}.db");
    readonly string id;

    public ConsoleRunTests()
    {
        id = db.Add("run", "sqlite", $"Data Source={file}").Id;
        Run("create table t(id integer primary key); insert into t values (1), (2), (3)").GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        db.Remove(id);
        SqliteConnection.ClearAllPools();
        File.Delete(file);
    }

    Task<QueryResult> Run(string sql) => db.QueryAsync(id, sql, 500, CancellationToken.None);

    async Task<long> Rows() => Convert.ToInt64((await Run("select count(*) from t")).Sets[0].Rows[0][0]);

    [Theory]
    [InlineData("select * from t; delete from t where id = 3", 1, 2)]
    [InlineData("delete from t where id = 3; select * from t", 1, 2)]
    [InlineData("select 1; delete from t where id > 1; insert into t values (4)", 3, 2)]
    [InlineData("select * from t; delete from t where id = 99", 0, 3)]
    [InlineData("delete from t where id = 3 returning id", 1, 2)]
    // Only eight results are shown; what comes after them still runs and is still counted.
    [InlineData("select 1; select 2; select 3; select 4; select 5; select 6; select 7; select 8; select 9; delete from t where id = 3", 1, 2)]
    public async Task A_script_that_returns_rows_also_says_how_many_it_changed(string sql, int changed, long left)
    {
        var result = await Run(sql);

        Assert.Null(result.Error);
        var told = Assert.Single(result.Sets, s => s.Columns.Count == 0);
        // First, so that a long list of rows never hides it.
        Assert.Same(told, result.Sets[0]);
        Assert.True(result.Sets.Count > 1);
        Assert.Equal(changed, told.Affected);
        Assert.Equal(left, await Rows());
    }

    [Theory]
    [InlineData("select * from t", 1, -1)]
    [InlineData("delete from t where id = 3", 0, 1)]
    [InlineData("delete from t where id = 1; delete from t where id = 2", 0, 2)]
    public async Task A_script_that_only_reads_or_only_writes_is_reported_as_before(string sql, int columns, int affected)
    {
        var only = Assert.Single((await Run(sql)).Sets);

        Assert.Equal(columns, only.Columns.Count);
        Assert.Equal(affected, only.Affected);
    }

    const string Endless = "with recursive n(i) as (select 1 union all select i + 1 from n) select count(*) from n";
    const string EndlessRows = "with recursive n(i) as (select 1 union all select i + 1 from n) select i from n";

    // SQLite never gives the thread back while it works, so the wait needs a thread of its own.
    Task<QueryResult> InTime(string sql, CancellationToken ct = default) =>
        Task.Run(() => db.QueryAsync(id, sql, 500, ct)).WaitAsync(TimeSpan.FromSeconds(10));

    [Fact]
    public async Task A_query_past_the_limit_is_stopped_and_says_so()
    {
        db.ConsoleLimit = TimeSpan.FromSeconds(1);

        var result = await InTime($"select 7 as x; {Endless}; delete from t");

        Assert.Equal("The database did not answer in time.", result.Error);
        // What had been read is kept, and nothing after the stopped statement runs.
        Assert.Equal(7L, Assert.Single(result.Sets).Rows[0][0]);
        Assert.Equal(3, await Rows());
    }

    // Only the first rows are shown, but the statement is read to its end before the next one runs.
    [Fact]
    public async Task A_query_that_never_ends_its_rows_is_stopped_too()
    {
        db.ConsoleLimit = TimeSpan.FromSeconds(1);

        var result = await InTime($"{EndlessRows}; delete from t");

        Assert.Equal("The database did not answer in time.", result.Error);
        var shown = Assert.Single(result.Sets);
        Assert.Equal((500, true), (shown.Rows.Count, shown.Truncated));
        Assert.Equal(3, await Rows());
    }

    [Fact]
    public async Task A_write_past_the_limit_is_rolled_back_and_the_ones_before_it_stay()
    {
        db.ConsoleLimit = TimeSpan.FromSeconds(1);

        var result = await InTime($"delete from t where id = 1; update t set id = ({Endless}) where id = 2");

        Assert.Equal("The database did not answer in time.", result.Error);
        Assert.Equal([2L, 3L], (await Run("select id from t order by id")).Sets[0].Rows.Select(r => r[0]));
    }

    [Fact]
    public async Task A_query_the_person_gives_up_on_is_stopped()
    {
        using var givenUp = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));

        var result = await InTime($"{Endless}; delete from t", givenUp.Token);

        Assert.NotNull(result.Error);
        Assert.Equal(3, await Rows());
    }

    // Each is too short to be asked whether to go on: only refusing to prepare the next one stops the script.
    [Fact]
    public async Task A_script_of_many_short_statements_is_stopped_at_the_limit()
    {
        db.ConsoleLimit = TimeSpan.FromMilliseconds(300);

        var result = await InTime(string.Concat(Enumerable.Repeat("insert into t default values;", 400_000)) + "delete from t where id <= 3");

        Assert.Equal("The database did not answer in time.", result.Error);
        Assert.Equal(3L, (await Run("select count(*) from t where id <= 3")).Sets[0].Rows[0][0]);
    }

    [Fact]
    public async Task A_vacuum_after_the_stopped_statement_does_not_run()
    {
        db.ConsoleLimit = TimeSpan.FromSeconds(1);
        var copy = file + ".copy";

        await InTime($"{Endless}; vacuum into '{copy}'");

        Assert.False(File.Exists(copy));
    }

    // A write too short to be asked whether to go on, which gets the lock it waited for only after the stop.
    // "begin immediate" makes the write itself wait; a reader makes its commit wait.
    [Theory]
    [InlineData("begin immediate", "delete from t where id = 1", false)]
    [InlineData("begin immediate", "delete from t where id = 1", true)]
    [InlineData("begin; select * from t", "begin; delete from t where id = 1; commit", false)]
    public async Task A_write_that_waited_past_the_stop_is_not_applied(string held, string sql, bool givesUp)
    {
        if (!givesUp) db.ConsoleLimit = TimeSpan.FromMilliseconds(500);
        using var givenUp = new CancellationTokenSource();
        Task<QueryResult> write;
        using (var other = new SqliteConnection($"Data Source={file};Pooling=False"))
        {
            other.Open();
            using var hold = other.CreateCommand();
            hold.CommandText = held;
            hold.ExecuteNonQuery();
            if (givesUp) givenUp.CancelAfter(500);
            write = InTime(sql, givenUp.Token);
            await Task.Delay(2000);
        }

        var result = await write;

        if (!givesUp) Assert.Equal("The database did not answer in time.", result.Error);
        Assert.Equal(3, await Rows());
    }

    // SQLite waits for a lock by itself, past the stop, so that wait has to end inside the minute too.
    [Fact]
    public async Task A_write_waiting_for_a_lock_that_is_kept_ends_within_the_minute()
    {
        using var other = new SqliteConnection($"Data Source={file};Pooling=False");
        other.Open();
        using var hold = other.CreateCommand();
        hold.CommandText = "begin immediate";
        hold.ExecuteNonQuery();

        var result = await Task.Run(() => db.QueryAsync(id, "delete from t", 500, default)).WaitAsync(TimeSpan.FromSeconds(65));

        Assert.Contains("database is locked", result.Error);
    }

    // abs() of the smallest integer is an error SQLite only finds when it gets to that row.
    const string Overflow = "select abs(-9223372036854775808)";
    const string SecondRowOverflows = "select abs(column1) from (values (1), (-9223372036854775808))";
    const string ThirdRowOverflows = "select abs(column1) from (values (1), (2), (-9223372036854775808))";
    const string OverflowError = "SQLite Error 1: 'integer overflow'.";
    const string DuplicateError = "SQLite Error 19: 'UNIQUE constraint failed: t.id'.";

    [Theory]
    // On the first row, on a later one, and on one past the rows that are shown.
    [InlineData($"{Overflow}; delete from t", 500, OverflowError)]
    [InlineData($"{SecondRowOverflows}; delete from t", 500, OverflowError)]
    [InlineData($"{ThirdRowOverflows}; delete from t", 1, OverflowError)]
    // In a later statement: one that reads, one that writes and one that cannot be prepared.
    [InlineData($"select 1; {SecondRowOverflows}; delete from t", 500, OverflowError)]
    [InlineData("select 1; select * from nope; delete from t", 500, "SQLite Error 1: 'no such table: nope'.")]
    [InlineData("select 1; insert into t values (1); delete from t", 500, DuplicateError)]
    // Past the eight results that are shown.
    [InlineData("select 1; select 2; select 3; select 4; select 5; select 6; select 7; select 8; insert into t values (1); delete from t", 500, DuplicateError)]
    // In a transaction the script opened, whose commit does not run either.
    [InlineData($"begin; delete from t; {Overflow}; commit", 500, OverflowError)]
    public async Task Nothing_runs_after_a_statement_that_fails(string sql, int maxRows, string error)
    {
        var result = await db.QueryAsync(id, sql, maxRows, CancellationToken.None);

        Assert.Equal(error, result.Error);
        Assert.Equal(3, await Rows());
    }

    [Fact]
    public async Task What_ran_before_a_statement_that_fails_stays()
    {
        var result = await Run($"delete from t where id = 1; select id from t order by id; {SecondRowOverflows}; delete from t");

        Assert.Equal(OverflowError, result.Error);
        Assert.Equal([2L, 3L], Assert.Single(result.Sets).Rows.Select(r => r[0]));
        Assert.Equal(2, await Rows());
    }

    // Negating it overflows, so a check of its size cannot use Math.Abs. In a write with RETURNING, failing to
    // show it also made the stop roll the write back and answer "constraint failed".
    [Theory]
    [InlineData("select -9223372036854775808")]
    [InlineData("delete from t where id = 1 returning -9223372036854775808")]
    [InlineData("insert into t values (4) returning -9223372036854775808")]
    public async Task The_smallest_integer_is_shown(string sql)
    {
        var result = await Run(sql);

        Assert.Null(result.Error);
        Assert.Equal("-9223372036854775808", Assert.Single(result.Sets, s => s.Columns.Count > 0).Rows[0][0]);
    }

    const string EightResults = "select 1; select 2; select 3; select 4; select 5; select 6; select 7; select 8; ";

    [Theory]
    [InlineData($"{EightResults}{SecondRowOverflows}; delete from t")]
    [InlineData($"begin; {EightResults}{SecondRowOverflows}; delete from t; commit")]
    public async Task Nothing_runs_after_a_failure_in_a_result_that_is_not_shown(string sql)
    {
        var result = await Run(sql);

        Assert.Equal(OverflowError, result.Error);
        Assert.Equal(3, await Rows());
    }

    // A script that says how to go on after an error still does.
    [Theory]
    [InlineData("select 1; insert or ignore into t values (1); delete from t where id = 1")]
    [InlineData("select 1; insert into t values (1) on conflict do nothing; delete from t where id = 1")]
    [InlineData("begin; savepoint s; delete from t; rollback to s; delete from t where id = 1; commit")]
    public async Task A_script_that_says_how_to_go_on_still_does(string sql)
    {
        Assert.Null((await Run(sql)).Error);
        Assert.Equal(2, await Rows());
    }

    // The program recreates data.db on every run: Windows refuses to delete a file the app still holds open.
    [Fact]
    public async Task The_console_lets_go_of_the_database_file()
    {
        Assert.Equal(3, await Rows());

        File.Delete(file);
        var recreated = await Run("create table t(id integer primary key); insert into t values (7)");

        Assert.Null(recreated.Error);
        Assert.Equal(1, await Rows());
    }

    [ServerFact("PG_TEST_POSTGRES")]
    public Task PostgreSql_says_how_many_rows_a_script_changed() =>
        AgainstServer("postgres", Environment.GetEnvironmentVariable("PG_TEST_POSTGRES")!);

    [ServerFact("PG_TEST_MYSQL")]
    public Task MySql_says_how_many_rows_a_script_changed() =>
        AgainstServer("mysql", Environment.GetEnvironmentVariable("PG_TEST_MYSQL")!);

    async Task AgainstServer(string provider, string connectionString)
    {
        var t = "run_" + Guid.NewGuid().ToString("N")[..8];
        var saved = db.Add(t, provider, connectionString);
        Task<QueryResult> Server(string sql) => db.QueryAsync(saved.Id, sql, 500, CancellationToken.None);
        try
        {
            Assert.Null((await Server($"create table {t}(id int primary key)")).Error);
            Assert.Null((await Server($"insert into {t} values (1), (2), (3)")).Error);

            Assert.NotEmpty(Assert.Single((await Server($"select id from {t}")).Sets).Columns);
            foreach (var (sql, changed) in ((string, int)[])[
                ($"select id from {t}; delete from {t} where id = 3", 1),
                ($"delete from {t} where id = 2; select id from {t}", 1),
                ($"select id from {t}; delete from {t} where id = 99", 0)])
            {
                var result = await Server(sql);
                Assert.Null(result.Error);
                var told = Assert.Single(result.Sets, s => s.Columns.Count == 0);
                Assert.Equal(changed, told.Affected);
            }
        }
        finally
        {
            await Server($"drop table {t}");
            db.Remove(saved.Id);
        }
    }
}
