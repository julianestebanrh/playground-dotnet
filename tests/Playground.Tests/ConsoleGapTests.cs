using Playground.App.Services;
using Xunit;

namespace Playground.Tests;

/// <summary>What the SQL console shows of a server's values, and scripts that went on or stopped without saying so.</summary>
[Collection("dotnet root")] // with ExplainTests: each rewrites the saved connections, which are one file
public sealed class ConsoleGapTests : IAsyncLifetime
{
    readonly DbService db = new(new ProjectService(new SdkService(), new NuGetService()));
    readonly string t = "gap_" + Guid.NewGuid().ToString("N")[..8];
    readonly string folder = Directory.CreateTempSubdirectory("gap-").FullName;
    readonly List<string> saved = [];
    readonly List<(string Id, string Sql)> cleanup = [];

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var (id, sql) in cleanup) await Run(id, sql);
        foreach (var id in saved) db.Remove(id);
        Directory.Delete(folder, true);
    }

    string Add(string provider, string cs)
    {
        var id = db.Add(t, provider, cs).Id;
        saved.Add(id);
        return id;
    }

    static string Env(string variable) => Environment.GetEnvironmentVariable(variable)!;

    Task<QueryResult> Run(string id, string sql) => db.QueryAsync(id, sql, 500, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

    /// <summary>A table of the rows 1, 2 and 3.</summary>
    async Task Table(string id)
    {
        Assert.Null((await Run(id, $"create table {t}(id int primary key)")).Error);
        cleanup.Add((id, $"drop table {t}"));
        Assert.Null((await Run(id, $"insert into {t} values (1), (2), (3)")).Error);
    }

    async Task<long> Rows(string id)
    {
        var result = await Run(id, $"select count(*) from {t}");
        Assert.Null(result.Error);
        return Convert.ToInt64(result.Sets[0].Rows[0][0]);
    }

    static string Shown(QueryResult result)
    {
        Assert.Null(result.Error);
        return string.Join(" | ", result.Sets[^1].Rows[0].Select(v => v?.ToString() ?? "NULL"));
    }

    // ───────────────────────────── PostgreSQL: values ─────────────────────────────

    [ServerTheory("PG_TEST_POSTGRES")]
    [InlineData("select interval '-1 mon'", "-1 mons 0 days 00:00:00")]
    [InlineData("select interval '-1 year -2 mons 3 days 04:05:06'", "-14 mons 3 days 04:05:06")]
    [InlineData("select interval '-3 days -04:05:06', interval '1 day 00:00:01'", "-3.04:05:06 | 1.00:00:01")]
    // Too long for a TimeSpan, which would wrap into another value.
    [InlineData("select interval '20000000 days'", "0 mons 20000000 days 00:00:00")]
    [InlineData("select interval '300000000 hours'", "(unreadable interval value)")]
    [InlineData("select interval '-infinity'", "(unreadable interval value)")]
    [InlineData("select array[interval '-1 mon', interval '1 hour', null]", "{\"-1 mons 0 days 00:00:00\",01:00:00,NULL}")]
    [InlineData("select array[interval '300000000 hours']", "(unreadable interval[] value)")]
    [InlineData("select array[1,2,3], array[1,null]", "{1,2,3} | {1,NULL}")]
    [InlineData("""select array[1.50,null]::numeric(10,2)[], array[true,null], array[1::bigint,null], array[1.5::float8,null]""", "{1.50,NULL} | {t,NULL} | {1,NULL} | {1.5,NULL}")]
    [InlineData("select array[date '2024-01-02', null], array[timestamp '2024-01-02 03:04:05', null]", "{{DATE},NULL} | {\"2024-01-02 03:04:05\",NULL}")]
    [InlineData("select '-1 mon'::interval(3), array['-1 mon'::interval(3)]", "-1 mons 0 days 00:00:00 | {\"-1 mons 0 days 00:00:00\"}")]
    [InlineData("""select array['a','b c',null,'null','','q"\']""", """{a,"b c",NULL,"null","","q\"\\"}""")]
    [InlineData("select array[[1,2],[3,4]], '{}'::int[]", "{{1,2},{3,4}} | {}")]
    [InlineData("""select array[true,false], array[1.50]::numeric[], array['\x0102'::bytea]""", "{t,f} | {1.50} | {0x0102}")]
    [InlineData("select array[timestamp '2024-01-02 03:04:05']", "{\"2024-01-02 03:04:05\"}")]
    [InlineData("select array[int4range(1,5)]", "{\"[1,5)\"}")]
    [InlineData("select B'101', array[B'1']", "101 | {1}")]
    public async Task PostgreSql_shows_the_value(string select, string shown)
        // A date is shown in the machine's own format, in an array as outside it.
        => Assert.Equal(shown.Replace("{DATE}", new DateOnly(2024, 1, 2).ToString()), Shown(await Run(Add("postgres", Env("PG_TEST_POSTGRES")), select)));

    [ServerFact("PG_TEST_POSTGRES")]
    public async Task PostgreSql_cuts_a_long_array_as_it_does_a_long_text()
    {
        var shown = Shown(await Run(Add("postgres", Env("PG_TEST_POSTGRES")), "select array(select generate_series(1, 100000))"));

        Assert.StartsWith("{1,2,3,", shown);
        Assert.EndsWith("…", shown);
        Assert.Equal(4001, shown.Length);
    }

    // ───────────────────────────── SQL Server: a transaction left open half way ─────────────────────────────

    // However "exec" is written, a transaction its batch leaves open ends the script there, which has to be said.
    [ServerTheory("PG_TEST_SQLSERVER")]
    [InlineData("declare @deny int = 1; select @deny exec('begin tran'); delete from {t}")]
    [InlineData("declare @grant int = 1; select @grant execute('begin tran'); delete from {t}")]
    [InlineData("declare @revoke int = 1; select @revoke exec('begin tran'); delete from {t}")]
    [InlineData("select $1exec('begin tran'); delete from {t}")]
    [InlineData("select 1 exec as#{t}; delete from {t}")]
    public async Task SqlServer_says_so_however_exec_is_written(string script)
    {
        var id = Add("sqlserver", Env("PG_TEST_SQLSERVER"));
        await Table(id);
        Assert.Null((await Run(id, $"create procedure [as#{t}] as exec('begin tran')")).Error);
        cleanup.Add((id, $"drop procedure [as#{t}]"));

        var result = await Run(id, script.Replace("{t}", t));

        Assert.Contains("Transaction count", result.Error);
        Assert.Equal(3, await Rows(id));
    }

    // A trigger's own open transaction does not end the script: the statements after it run.
    [ServerTheory("PG_TEST_SQLSERVER")]
    [InlineData("begin tran")]
    [InlineData("exec('begin tran')")]
    [InlineData("exec sp_executesql N'begin tran'")]
    public async Task SqlServer_goes_on_after_a_trigger_leaves_a_transaction_open(string body)
    {
        var id = Add("sqlserver", Env("PG_TEST_SQLSERVER"));
        await Table(id);
        Assert.Null((await Run(id, $"create trigger {t}_on on {t} after insert as {body}")).Error);

        var result = await Run(id, $"insert into {t} values (4); select 'reached'");

        Assert.Equal("reached", Shown(result));
        // Left open, the transaction is rolled back when the console lets go of the connection.
        Assert.Equal(3, await Rows(id));
    }
}
