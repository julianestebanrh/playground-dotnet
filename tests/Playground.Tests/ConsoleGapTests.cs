using System.Diagnostics;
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

    /// <summary>The console creates the extension itself, so its driver had loaded the types without it.</summary>
    async Task<string> WithHstore()
    {
        var id = Add("postgres", Env("PG_TEST_POSTGRES"));
        Assert.Null((await Run(id, "create extension if not exists hstore")).Error);
        return id;
    }

    // As PostgreSQL writes them.
    [ServerTheory("PG_TEST_POSTGRES")]
    [InlineData("""select 'a=>1, b=>NULL, c=>"NULL"'::hstore""", """
        "a"=>"1", "b"=>NULL, "c"=>"NULL"
        """)]
    [InlineData("""select '"c d"=>"e\"f\\g"'::hstore""", """
        "c d"=>"e\"f\\g"
        """)]
    [InlineData("select ''::hstore, null::hstore", " | NULL")]
    [InlineData("select array['a=>1'::hstore, null, '']", """{"\"a\"=>\"1\"",NULL,""}""")]
    [InlineData("select row(1, 'a=>NULL'::hstore)", """{1,"\"a\"=>NULL"}""")]
    [InlineData("select row(array['a=>1'::hstore])", """{{"\"a\"=>\"1\""}}""")]
    public async Task PostgreSql_shows_an_hstore(string select, string shown) =>
        Assert.Equal(shown, Shown(await Run(await WithHstore(), select)));

    [ServerFact("PG_TEST_POSTGRES")]
    public async Task PostgreSql_names_and_cuts_a_long_hstore()
    {
        var result = await Run(await WithHstore(), "select hstore(array_agg(i::text), array_agg(repeat('x', 100))) from generate_series(1, 100) i");

        Assert.Equal("hstore", result.Sets[0].Columns[0].Type);
        var shown = Shown(result);
        Assert.EndsWith("…", shown);
        Assert.Equal(4001, shown.Length);
    }

    /// <summary>An enum type of the labels "happy" and "very sad", made over the connection given.</summary>
    async Task Mood(string id)
    {
        Assert.Null((await Run(id, $"create type {t}_mood as enum ('happy', 'very sad')")).Error);
        cleanup.Add((id, $"drop type {t}_mood"));
    }

    [ServerTheory("PG_TEST_POSTGRES")]
    [InlineData("select 'very sad'::{mood}", "very sad")]
    [InlineData("select array['happy', 'very sad', null]::{mood}[]", """{happy,"very sad",NULL}""")]
    [InlineData("select row('very sad'::{mood}, array['happy'::{mood}])", """{"very sad",{happy}}""")]
    public async Task PostgreSql_shows_an_enum_the_console_has_just_created(string select, string shown)
    {
        var id = Add("postgres", Env("PG_TEST_POSTGRES") + $";Application Name={t}");
        Assert.Null((await Run(id, "select 1")).Error);
        await Mood(id);

        Assert.Equal(shown, Shown(await Run(id, select.Replace("{mood}", $"{t}_mood"))));
    }

    // Nothing tells the console of a type made by someone else until it meets it: the next run shows it.
    [ServerTheory("PG_TEST_POSTGRES")]
    [InlineData("select 'very sad'::{mood}", "very sad")]
    [InlineData("select array['very sad'::{mood}]", """{"very sad"}""")]
    [InlineData("select row('very sad'::{mood})", """{"very sad"}""")]
    public async Task PostgreSql_shows_an_enum_created_by_someone_else_on_the_next_run(string select, string shown)
    {
        var console = Add("postgres", Env("PG_TEST_POSTGRES") + $";Application Name={t}");
        Assert.Null((await Run(console, "select 1")).Error);
        await Mood(Add("postgres", Env("PG_TEST_POSTGRES")));
        select = select.Replace("{mood}", $"{t}_mood");

        Assert.StartsWith("(unreadable ", Shown(await Run(console, select)));
        Assert.Equal(shown, Shown(await Run(console, select)));
    }

    // Npgsql makes the parts of a record itself, an interval into a TimeSpan that may be another value.
    [ServerTheory("PG_TEST_POSTGRES")]
    [InlineData("select row(interval '-1 mon')", "(unreadable record value)")]
    [InlineData("select row(1, row(interval '-1 year'))", "(unreadable record value)")]
    [InlineData("select v from (values (interval '20000000 days')) v(d)", "(unreadable record value)")]
    [InlineData("select row(interval '-infinity')", "(unreadable record value)")]
    [InlineData("select array[row(interval '-1 mon')]", "(unreadable record[] value)")]
    [InlineData("select array[[row(interval '300000000 hours')]]", "(unreadable record[] value)")]
    [InlineData("select array(select row(interval '-13 mons 1 day'))", "(unreadable record[] value)")]
    [InlineData("select row(1, 'a', time '10:00')", null)]
    public async Task PostgreSql_never_shows_a_wrong_interval_inside_a_record(string select, string? shown)
    {
        var value = Shown(await Run(Add("postgres", Env("PG_TEST_POSTGRES")), select));

        if (shown is null) Assert.StartsWith("{1,a,", value);
        else Assert.Equal(shown, value);
    }

    [ServerFact("PG_TEST_POSTGRES")]
    public async Task PostgreSql_never_shows_a_wrong_interval_of_a_domain_in_an_array()
    {
        var first = Add("postgres", Env("PG_TEST_POSTGRES"));
        Assert.Null((await Run(first, $"create domain {t}_d as interval")).Error);
        cleanup.Add((first, $"drop domain {t}_d"));
        // Npgsql reads the types of a connection string once, so another one knows the new type.
        var second = Add("postgres", Env("PG_TEST_POSTGRES") + $";Application Name={t}");

        var value = Shown(await Run(second, $"select array['-1 mon'::{t}_d]"));

        Assert.DoesNotContain("00:00:00}", value);
    }

    // Only what may hold an interval is looked into: a long "bytea" is not walked byte by byte.
    [ServerTheory("PG_TEST_POSTGRES")]
    [InlineData("select decode(repeat('ab', 1000000), 'hex') from generate_series(1, 100)", 1_000_000_000)]
    [InlineData("select repeat('1', 1000000)::varbit from generate_series(1, 100)", 100_000_000)]
    public async Task PostgreSql_reads_long_values_without_copying_them_over_and_over(string select, long most)
    {
        var id = Add("postgres", Env("PG_TEST_POSTGRES"));
        var before = GC.GetTotalAllocatedBytes(true);

        var result = await Run(id, select);

        Assert.Null(result.Error);
        Assert.InRange(GC.GetTotalAllocatedBytes(true) - before, 0, most);
    }

    // ───────────────────────────── SQL Server: a transaction left open half way ─────────────────────────────

    // However "exec" is written, a transaction its batch leaves open ends the script there, which has to be said.
    [ServerTheory("PG_TEST_SQLSERVER")]
    [InlineData("declare @deny int = 1; select @deny exec('begin tran'); delete from {t}")]
    [InlineData("declare @grant int = 1; select @grant execute('begin tran'); delete from {t}")]
    [InlineData("declare @revoke int = 1; select @revoke exec('begin tran'); delete from {t}")]
    [InlineData("select $1exec('begin tran'); delete from {t}")]
    [InlineData("select 1 exec as#{t}; delete from {t}")]
    [InlineData("select 1e1exec('begin tran'); delete from {t}")]
    [InlineData("select 1.e1exec('begin tran'); delete from {t}")]
    [InlineData("select $1.5exec('begin tran'); delete from {t}")]
    [InlineData("select -$1exec('begin tran'); delete from {t}")]
    [InlineData("select $-1exec('begin tran'); delete from {t}")]
    [InlineData("select £1exec('begin tran'); delete from {t}")]
    [InlineData("select£1exec('begin tran'); delete from {t}")]
    [InlineData("select€12exec('begin tran'); delete from {t}")]
    [InlineData("select£.5exec('begin tran'); delete from {t}")]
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

    // A name that only ends in "exec" runs no other batch, so the open transaction goes unsaid, as before.
    [ServerTheory("PG_TEST_SQLSERVER")]
    [InlineData("begin tran; select 1 as last_exec")]
    [InlineData("begin tran; select 1 as LastExecute")]
    [InlineData("begin tran; select 1 as a1exec, 2 as a$1exec, 3 as t#exec")]
    [InlineData("declare @noexec int = 1; begin tran; select @noexec")]
    [InlineData("set noexec off; begin tran; select 1")]
    public async Task SqlServer_stays_quiet_for_a_name_that_ends_in_exec(string script)
        => Assert.Null((await Run(Add("sqlserver", Env("PG_TEST_SQLSERVER")), script)).Error);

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

    // ───────────────────────────── MySQL: a local file that cannot be read ─────────────────────────────

    const string CannotBeRead = "cannot be read, so nothing in the script ran.";

    // Refused before connecting, so no server is needed: any other script gets as far as failing to connect.
    [Theory]
    [InlineData("load data local infile '/nope' into table t", true)]
    [InlineData("delete from t; LOAD XML LOW_PRIORITY LOCAL INFILE \"/nope\" INTO TABLE t", true)]
    [InlineData("load data /* a */ concurrent -- b\n local infile _utf8mb4'/nope' into table t", true)]
    [InlineData("/*!50100 load data local infile '/nope' into table t */", true)]
    [InlineData("load data local infile '{folder}' into table t", true)]
    [InlineData("load data local infile'/nope' into table t", true)]
    [InlineData("load xml local infile\"/nope\" into table t", true)]
    [InlineData("load /*!50100 data */ local infile '/nope' into table t", true)]
    [InlineData("load data /*!50100 local */ infile '/nope' into table t", true)]
    [InlineData("load data local /*! infile */ '/nope' into table t", true)]
    [InlineData("load data /*M!100100 local */ infile/**/'/nope' into table t", true)]
    [InlineData("load data /*+ x */ local infile '/nope' into table t", true)]
    [InlineData("select '/*', '*/'; load data local infile '/nope' into table t", true)]
    [InlineData("select 2*/* it's */3; load data local infile '/nope' into table t", true)]
    [InlineData("select 2*/* a \" b */3; load data local infile '/nope' into table t", true)]
    [InlineData("/*! select 2 */*3; load data local infile '/nope' into table t", true)]
    [InlineData("/*!99999 it's */ load data local infile '/nope' into table t", true)]
    [InlineData("select 1 --\u0001'\n; load data local infile '/nope' into table t", true)]
    [InlineData("select 2*/* load data local infile '/nope' into table t */3", false)]
    [InlineData("/* load data local infile '/nope' */ select 1", false)]
    [InlineData("select 'load data local infile \"/nope\"'", false)]
    [InlineData("-- load data local infile '/nope'\nselect 1", false)]
    [InlineData("load data infile '/nope' into table t", false)]
    public async Task MySql_runs_nothing_of_a_script_with_a_local_file_that_cannot_be_read(string sql, bool refused)
    {
        var id = Add("mysql", "Server=127.0.0.1;Port=1;User=nobody;ConnectionTimeout=2;SslMode=VerifyCA;AllowLoadLocalInfile=true");

        var result = await Run(id, sql.Replace("{folder}", folder.Replace("\\", "/")));

        Assert.NotNull(result.Error);
        Assert.Equal(refused, result.Error.Contains(CannotBeRead));
    }

    // .NET reads where a link points from its text, which through a linked folder is not where the system goes.
    [Fact]
    public async Task MySql_does_not_refuse_a_file_reached_through_links()
    {
        if (OperatingSystem.IsWindows()) return;
        Directory.CreateDirectory(Path.Combine(folder, "other", "real"));
        await File.WriteAllTextAsync(Path.Combine(folder, "other", "data.csv"), "4\n");
        File.CreateSymbolicLink(Path.Combine(folder, "other", "real", "rows.csv"), "../data.csv");
        Directory.CreateSymbolicLink(Path.Combine(folder, "linked"), Path.Combine(folder, "other", "real"));
        var id = Add("mysql", "Server=127.0.0.1;Port=1;User=nobody;ConnectionTimeout=2;SslMode=VerifyCA;AllowLoadLocalInfile=true");

        var result = await Run(id, $"load data local infile '{folder}/linked/rows.csv' into table t");

        Assert.NotNull(result.Error);
        Assert.DoesNotContain(CannotBeRead, result.Error);
    }

    string Verified() => Add("mysql", $"{Env("PG_TEST_MYSQL")};SslMode=VerifyCA;SslCa={Env("PG_TEST_MYSQL_CA")};AllowLoadLocalInfile=true");

    [ServerFact("PG_TEST_MYSQL_CA")]
    public async Task MySql_stops_nothing_half_way_for_a_local_file_under_a_verified_certificate()
    {
        var id = Verified();
        await Table(id);

        var result = await Run(id, $"delete from {t} where id = 1; load data local infile '/nope' into table {t}; delete from {t}");

        Assert.Equal($"The file '/nope' {CannotBeRead}", result.Error);
        Assert.Equal(3, await Rows(id));
    }

    // The name is read as the server reads it, so a file that can be read is still loaded.
    [ServerTheory("PG_TEST_MYSQL_CA")]
    [InlineData("rows.csv", "rows.csv")]
    [InlineData("it's.csv", @"it\'s.csv")]
    [InlineData("it's.csv", "it''s.csv")]
    [InlineData("a -- #b.csv", "a -- #b.csv")]
    public async Task MySql_loads_a_local_file_it_can_read(string name, string written)
    {
        var id = Verified();
        await Table(id);
        await File.WriteAllTextAsync(Path.Combine(folder, name), "4\n5\n");

        var result = await Run(id, $"load data local infile '{folder.Replace("\\", "/")}/{written}' into table {t}");

        Assert.Null(result.Error);
        Assert.Equal(5, await Rows(id));
    }

    // A named pipe is read once: whatever opens it ahead of the driver takes what is written to it.
    [ServerTheory("PG_TEST_MYSQL_CA")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MySql_loads_from_a_named_pipe(bool throughALink)
    {
        if (OperatingSystem.IsWindows()) return;
        var id = Verified();
        await Table(id);
        var pipe = Path.Combine(folder, "pipe");
        using (var make = Process.Start("mkfifo", [pipe])) await make.WaitForExitAsync();
        using var writer = Process.Start("/bin/sh", ["-c", $"printf '4\\n5\\n' > '{pipe}'"]);
        if (throughALink) pipe = File.CreateSymbolicLink(pipe + "-link", pipe).FullName;
        try
        {
            // The check runs before the first wait of the run, which needs a thread of its own to be given up on.
            var result = await Task.Run(() => Run(id, $"load data local infile '{pipe}' into table {t}")).WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Null(result.Error);
            Assert.Equal(5, await Rows(id));
        }
        finally { if (!writer.HasExited) writer.Kill(); }
    }
}
