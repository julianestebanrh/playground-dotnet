using System.Text.Json;
using Microsoft.Data.Sqlite;
using Playground.App.Core;
using Playground.App.Services;
using Xunit;

namespace Playground.Tests;

/// <summary>Plans for the queries a program ran. Asking for a plan must never run the query.</summary>
[Collection("dotnet root")] // the last test builds and runs for real
public sealed class ExplainTests : IAsyncLifetime
{
    readonly SdkService sdks = new();
    readonly ProjectService projects;
    readonly DbService db;
    readonly Runner runner;
    string name = "";

    public ExplainTests()
    {
        projects = new ProjectService(sdks, new NuGetService());
        db = new DbService(projects);
        runner = new Runner(projects, sdks, db);
    }

    public async Task InitializeAsync()
    {
        name = (await projects.CreateAsync("plan-" + Guid.NewGuid().ToString("N")[..6], "hello", null, CancellationToken.None)).Name;
        Sql("create table item(id integer primary key, price int); create index ix_price on item(price); insert into item(price) values (1), (2)");
    }

    public async Task DisposeAsync()
    {
        await runner.StopWarmAsync(name);
        SqliteConnection.ClearAllPools();
        projects.Delete(name);
    }

    string Database => Path.Combine(projects.Dir(name), "data.db");

    object? Sql(string text)
    {
        using var conn = new SqliteConnection($"Data Source={Database};Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = text;
        return cmd.ExecuteScalar();
    }

    ExplainRequest Request(string sql, string? file = null, params QueryArg[] args) =>
        new(sql, new QueryTarget("sqlite", null, null, null, file ?? Database), [.. args], args.Length);

    Task<ResultSet> Explain(ExplainRequest request) => db.ExplainAsync(name, request, CancellationToken.None);

    static string Text(ResultSet plan) => string.Join("\n", plan.Rows.Select(r => r[0]));

    [Fact]
    public async Task A_captured_query_shows_the_plan_the_database_would_use()
    {
        var plan = await Explain(Request("-- tagged by EF\n\nSELECT * FROM item WHERE price > @p;", args: new QueryArg("@p", "Int32", null, "1")));

        Assert.Contains("ix_price", Text(plan));
    }

    [Theory]
    [InlineData("select 1; delete from item")]
    [InlineData("delete from item where id = 1; delete from item")]
    [InlineData("drop table item")]
    [InlineData("analyze delete from item")]
    [InlineData("vacuum")]
    [InlineData("select /*! 1 */ 1")]
    [InlineData("select * from item where price > …")]
    public async Task Anything_but_one_whole_query_is_refused_and_nothing_runs(string sql)
    {
        await Assert.ThrowsAsync<ApiException>(() => Explain(Request(sql)));

        Assert.Equal(2L, Sql("select count(*) from item"));
    }

    // Each of these once passed the check by hiding a keyword in a comment, and EXPLAIN ANALYZE runs the statement.
    [Theory]
    [InlineData("/**/ analyze /**/ select 1")]
    [InlineData("--select\nanalyze select 1")]
    [InlineData("/* /* */ select */ analyze select 1")]
    [InlineData("/**/ pragma hard_heap_limit=1 --*/select")]
    public async Task A_keyword_inside_a_comment_does_not_count(string sql)
    {
        // Refused before any database is chosen, so this holds for the servers too.
        var request = Request(sql) with { Target = new QueryTarget("postgres", "nowhere", null, "none", null) };

        var error = await Assert.ThrowsAsync<ApiException>(() => Explain(request));

        Assert.Contains("Only a single", error.Message);
    }

    [Fact]
    public async Task A_link_in_the_project_to_a_database_outside_it_is_not_followed()
    {
        var outside = Directory.CreateTempSubdirectory("pg-outside-").FullName;
        File.Copy(Database, Path.Combine(outside, "other.db"));
        var link = Path.Combine(projects.Dir(name), "linked");
        try { Directory.CreateSymbolicLink(link, outside); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return; } // Windows without the right to link
        try
        {
            await Assert.ThrowsAsync<ApiException>(() => Explain(Request("select * from item", Path.Combine(link, "other.db"))));
        }
        finally { Directory.Delete(link); Directory.Delete(outside, true); }
    }

    [Fact]
    public async Task A_broken_saved_connection_does_not_block_the_ones_after_it()
    {
        var outside = Directory.CreateTempSubdirectory("pg-saved-").FullName;
        var loop = Path.Combine(outside, "loop.db");
        try { File.CreateSymbolicLink(loop, loop); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return; } // Windows without the right to link
        var good = Path.Combine(outside, "good.db");
        File.Copy(Database, good);
        var saved = new[] { db.Add("loop-" + name, "sqlite", $"Data Source={loop}"), db.Add("good-" + name, "sqlite", $"Data Source={good}") };
        try { Assert.Contains("ix_price", Text(await Explain(Request("select * from item where price > 1", good)))); }
        finally
        {
            foreach (var connection in saved) db.Remove(connection.Id);
            SqliteConnection.ClearAllPools();
            Directory.Delete(outside, true);
        }
    }

    [Fact]
    public async Task Malformed_requests_are_refused_instead_of_crashing()
    {
        await Assert.ThrowsAsync<ApiException>(() => Explain(Request("select 1") with { Args = [null!], ParamCount = 1 }));
        await Assert.ThrowsAsync<ApiException>(() => Explain(Request("select 1", "bad\0path")));
    }

    [Fact]
    public async Task A_statement_with_no_steps_says_so_instead_of_showing_nothing()
    {
        var plan = await Explain(Request("insert into item(price) values (3)"));

        Assert.NotEmpty(plan.Rows);
    }

    [Fact]
    public async Task Explaining_a_delete_does_not_delete()
    {
        await Explain(Request("delete from item"));

        Assert.Equal(2L, Sql("select count(*) from item"));
    }

    [Fact]
    public async Task A_database_outside_the_project_that_was_never_added_is_not_opened()
    {
        var other = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".db");

        await Assert.ThrowsAsync<ApiException>(() => Explain(Request("select 1", other)));

        Assert.False(File.Exists(other));
    }

    [Fact]
    public async Task Parameters_that_were_not_captured_are_reported()
    {
        var request = Request("select * from item where price > @p") with { Args = null, ParamCount = 1 };

        var error = await Assert.ThrowsAsync<ApiException>(() => Explain(request));

        Assert.Contains("parameter", error.Message);
    }

    [Fact]
    public async Task A_query_captured_from_a_real_run_can_be_explained()
    {
        File.WriteAllText(Path.Combine(projects.Dir(name), "Program.cs"), """
            using var conn = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=data.db").Profile();
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "select id from item where price > $min";
            var min = cmd.CreateParameter();
            min.ParameterName = "$min";
            min.Value = 1;
            cmd.Parameters.Add(min);
            cmd.ExecuteScalar();
            """);
        File.WriteAllText(Path.Combine(projects.Dir(name), "app.csproj"), File.ReadAllText(Path.Combine(projects.Dir(name), "app.csproj"))
            .Replace("</Project>", "<ItemGroup><PackageReference Include=\"Microsoft.Data.Sqlite\" Version=\"10.0.0\" /></ItemGroup></Project>"));

        var events = new List<JsonElement>();
        await foreach (var ev in runner.Start(name, new RunOptions(null, 60, false)).Events.Reader.ReadAllAsync())
            events.Add(JsonSerializer.SerializeToElement(ev));
        var sql = events.Single(e => e.TryGetProperty("k", out var kind) && kind.GetString() == "sql").GetProperty("d");
        var request = sql.Deserialize<ExplainRequest>(Net.Json)! with { Sql = sql.GetProperty("text").GetString() };

        Assert.Contains("ix_price", Text(await Explain(request)));
    }
}
