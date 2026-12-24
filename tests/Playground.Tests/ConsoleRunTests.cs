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
