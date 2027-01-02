using System.Net;
using System.Net.Sockets;
using Microsoft.Data.Sqlite;
using Npgsql;
using Playground.App.Core;
using Playground.App.Services;
using Xunit;

namespace Playground.Tests;

/// <summary>Plan warnings and the benchmark of the SQL console. A benchmark repeats a query, so it must only read.</summary>
[Collection("dotnet root")] // with ExplainTests: each rewrites the saved connections, which are one file
public sealed class BenchmarkTests : IDisposable
{
    readonly DbService db = new(new ProjectService(new SdkService(), new NuGetService())) { BenchmarkTime = TimeSpan.FromMilliseconds(100) };
    readonly string file = Path.Combine(Path.GetTempPath(), $"bench-{Guid.NewGuid():N}.db");
    readonly string id;

    public BenchmarkTests()
    {
        id = db.Add("bench", "sqlite", $"Data Source={file}").Id;
        Run("""
            create table item(id integer primary key, price int, name text);
            create table tag(item_id int, label text);
            insert into item(price, name) values (1, 'a'), (2, 'b'), (3, 'c');
            insert into tag values (1, 'x'), (2, 'y')
            """);
    }

    public void Dispose()
    {
        db.Remove(id);
        SqliteConnection.ClearAllPools();
        File.Delete(file);
    }

    void Run(string sql)
    {
        var result = db.QueryAsync(id, sql, 500, CancellationToken.None).GetAwaiter().GetResult();
        Assert.Null(result.Error);
    }

    long Count() => Convert.ToInt64(db.QueryAsync(id, "select count(*) from item", 1, CancellationToken.None).GetAwaiter().GetResult().Sets[0].Rows[0][0]);

    async Task<List<string>> Warnings(string sql) => (await db.ExplainConsoleAsync(id, sql, CancellationToken.None)).Warnings ?? [];

    Task<BenchmarkResult> Bench(string sql) => db.BenchmarkAsync(id, sql, CancellationToken.None);

    // A hint changes the plan, so it has to reach the database; at the head it would hide the keyword.
    [Theory]
    [InlineData("select /*+ NO_INDEX(t) */ 1 /* gone */", "select /*+ NO_INDEX(t) */ 1  ")]
    [InlineData("/*+ SeqScan(t) */ select 1", "  select 1")]
    public void Only_a_hint_inside_a_statement_is_kept(string sql, string left)
    {
        Assert.Equal(left, DbService.WithoutComments("mysql", sql));
    }

    // Only a hint that stays within its own query is kept: the rest is an ordinary comment.
    [Theory]
    [InlineData("select 1;\n/*+------*/\nselect 2", 2)]
    [InlineData("select 1;\n/*+ trailing */", 1)]
    [InlineData("select 1 /*+ ; select 2 -- */", 1)]
    [InlineData("select /*+ a; b */ 1", 1)]
    public async Task A_hint_like_comment_never_becomes_a_query(string sql, int count) =>
        Assert.Equal(count, (await Bench(sql)).Queries.Count);

    [Fact]
    public void A_PostgreSql_escape_string_is_kept_whole()
    {
        foreach (var sql in new[] { @"select E'don\'t -- stop' as x", @"select E'it''s \' -- stop' as x" })
            Assert.Equal(sql, DbService.WithoutComments("postgres", sql));
    }

    [Fact]
    public async Task A_benchmark_out_of_time_says_so_and_stops_reading()
    {
        db.BenchmarkLimit = TimeSpan.FromSeconds(1);

        var error = await Assert.ThrowsAsync<ApiException>(
            () => Bench("with recursive n(i) as (select 1 union all select i + 1 from n) select count(*) from item, n"));

        Assert.Equal("The database did not answer in time.", error.Message);
        // A statement still reading would keep the write waiting.
        var write = await db.QueryAsync(id, "insert into item(price, name) values (4, 'd')", 1, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Null(write.Error);
    }

    const string Runaway = "with recursive n(i) as (select 1 union all select i + 1 from n) select count(*) from item, n";

    [Fact]
    public async Task A_benchmark_out_of_time_keeps_what_it_measured()
    {
        db.BenchmarkLimit = TimeSpan.FromSeconds(1);

        var result = await Bench($"select * from item where price = 2; {Runaway}; select * from item");

        Assert.True(result.TimedOut);
        var (first, stuck, never) = (result.Queries[0], result.Queries[1], result.Queries[2]);
        // No timed run was reached: its figures are those of the first one.
        Assert.Equal((1, 0), (first.Rows, first.Runs));
        Assert.True(first.MedianMs > 0 && first.MinMs == first.MedianMs && first.P95Ms == first.MedianMs);
        Assert.StartsWith("Full scan of item:", Assert.Single(first.Warnings));
        Assert.All([stuck, never], q =>
        {
            Assert.Equal((null, 0), (q.Rows, q.Runs));
            Assert.Equal((null, null, null), (q.MinMs, q.MedianMs, q.P95Ms));
            Assert.NotEmpty(q.Plan);
        });
        // A statement still reading would keep the write waiting.
        var write = await db.QueryAsync(id, "insert into item(price, name) values (4, 'd')", 1, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Null(write.Error);
    }

    // An interrupt sent while a statement waits for a lock finds nothing running, and is lost.
    [Fact]
    public async Task A_query_kept_waiting_by_a_lock_past_the_limit_is_stopped_all_the_same()
    {
        db.BenchmarkLimit = TimeSpan.FromSeconds(4);
        using (var other = new SqliteConnection($"Data Source={file};Pooling=False"))
        {
            other.Open();
            int? locked = null;
            // Taken between the two first runs: the first query is measured, and the second one has to wait.
            db.BeforeFirstRun = i => { if (i == 1) locked = SQLitePCL.raw.sqlite3_exec(other.Handle, "begin exclusive"); };

            var result = await Bench($"select * from item; {Runaway}");

            Assert.Equal(SQLitePCL.raw.SQLITE_OK, locked);
            Assert.True(result.TimedOut);
            Assert.Null(result.Queries[1].Rows);
        }
        await Task.Delay(1000); // long enough for the abandoned statement to start reading, were it not stopped

        // On a thread of its own: SQLite waits for the lock without ever giving this one back.
        var write = await Task.Run(() => db.QueryAsync(id, "insert into item(price, name) values (4, 'd')", 1, CancellationToken.None))
            .WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Null(write.Error);
    }

    [Fact]
    public async Task Timed_runs_cut_short_by_the_limit_still_count()
    {
        db.BenchmarkTime = TimeSpan.FromMinutes(1);
        db.BenchmarkLimit = TimeSpan.FromSeconds(5);

        var result = await Bench("with recursive n(i) as (select 1 union all select i + 1 from n where i < 2000000) select count(*) from n");

        Assert.True(result.TimedOut);
        var query = Assert.Single(result.Queries);
        Assert.InRange(query.Runs, 1, 49);
        Assert.Equal(1, query.Rows);
    }

    [Fact]
    public async Task A_benchmark_the_person_gives_up_on_answers_nothing()
    {
        using var givenUp = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => db.BenchmarkAsync(id, $"select 1; {Runaway}", givenUp.Token));
    }

    // The driver gives up on one statement before the benchmark's own limit does.
    [ServerFact("PG_TEST_POSTGRES")]
    public Task PostgreSql_keeps_what_it_measured_when_a_statement_runs_out_of_time() =>
        StatementOutOfTime("postgres", Environment.GetEnvironmentVariable("PG_TEST_POSTGRES")!, "select pg_sleep(20)");

    // Every query is planned before any is measured, so the slow one has to be quick to explain: a join of
    // information_schema is not, and takes longer with every table the server holds.
    [ServerFact("PG_TEST_MYSQL")]
    public Task MySql_keeps_what_it_measured_when_a_statement_runs_out_of_time() =>
        StatementOutOfTime("mysql", Environment.GetEnvironmentVariable("PG_TEST_MYSQL")!, "select sleep(20)");

    async Task StatementOutOfTime(string provider, string connectionString, string slow)
    {
        db.BenchmarkStatementTimeout = TimeSpan.FromSeconds(1);
        var saved = db.Add("slow", provider, connectionString);
        try
        {
            var result = await db.BenchmarkAsync(saved.Id, $"select 1; {slow}", CancellationToken.None);

            Assert.True(result.TimedOut);
            Assert.Equal((1, null), (result.Queries[0].Rows, result.Queries[1].Rows));
            Assert.True(result.Queries[0].MedianMs > 0);
        }
        finally { db.Remove(saved.Id); }
    }

    // Npgsql words a read that ran out of time "Exception while reading from stream", which says nothing to a person.
    [Fact]
    public async Task A_PostgreSql_server_that_stops_answering_is_said_to_be_too_slow()
    {
        using var mute = new TcpListener(IPAddress.Loopback, 0); // takes the connection and never says a word
        mute.Start();
        var port = ((IPEndPoint)mute.LocalEndpoint).Port;
        var cs = $"Host=127.0.0.1;Port={port};Username=u;Database=d;Timeout=2;SSL Mode=Disable;GSS Encryption Mode=Disable";
        var saved = db.Add("mute", "postgres", cs);
        const string TooSlow = "The database did not answer in time.";
        try
        {
            var benchmark = await Assert.ThrowsAsync<ApiException>(() => db.BenchmarkAsync(saved.Id, "select 1", CancellationToken.None));
            var explain = await Assert.ThrowsAsync<ApiException>(() => db.ExplainConsoleAsync(saved.Id, "select 1", CancellationToken.None));
            var run = await db.QueryAsync(saved.Id, "select 1", 1, CancellationToken.None);
            var test = await db.TestRawAsync("postgres", cs, CancellationToken.None);

            Assert.Equal((TooSlow, TooSlow, TooSlow, TooSlow), (benchmark.Message, explain.Message, run.Error, test.Error));
        }
        finally { db.Remove(saved.Id); }
    }

    // Other waits that run out of time already say what was waited for.
    [Theory]
    [InlineData("Failed to connect to db:5432")]
    [InlineData("The connection pool has been exhausted, either raise 'Max Pool Size' (currently 1) or 'Timeout' (currently 2 seconds) in your connection string.")]
    public void A_wait_other_than_for_an_answer_keeps_its_own_words(string words) =>
        Assert.Equal(words, DbService.Reason(new NpgsqlException(words, new TimeoutException())));

    [Fact]
    public async Task Explain_warns_about_a_whole_table_read_until_an_index_serves_the_filter()
    {
        var warning = Assert.Single(await Warnings("select * from item where price = 2"));
        Assert.StartsWith("Full scan of item:", warning);

        Run("create index ix_price on item(price)");

        Assert.Empty(await Warnings("select * from item where price = 2"));
    }

    [Fact]
    public async Task Explain_warns_about_a_sort_no_index_serves()
    {
        var warnings = await Warnings("select * from item order by name");

        Assert.Contains(warnings, w => w.Contains("ORDER BY"));
    }

    [Fact]
    public async Task Explain_warns_about_an_index_the_database_builds_for_one_query()
    {
        var warnings = await Warnings("select * from item join tag on tag.item_id = item.price");

        Assert.Contains(warnings, w => w.Contains("temporary index"));
    }

    [Fact]
    public async Task Each_select_is_timed_and_carries_the_warnings_of_its_plan()
    {
        var result = await Bench("""
            -- by primary key
            select * from item where id = 2;
            /* by a column with no index */
            select * from item where price = 2;
            """);

        Assert.Equal(2, result.Queries.Count);
        Assert.False(result.TimedOut);
        Assert.All(result.Queries, q =>
        {
            Assert.Equal(1, q.Rows);
            Assert.True(q.Runs >= 1);
            Assert.True(q.MinMs > 0 && q.MinMs <= q.MedianMs && q.MedianMs <= q.P95Ms);
        });
        Assert.Contains("item where id = 2", result.Queries[0].Sql);
        Assert.Empty(result.Queries[0].Warnings);
        Assert.StartsWith("Full scan of item:", Assert.Single(result.Queries[1].Warnings));
        Assert.Contains("SCAN item", result.Queries[1].Plan);
    }

    [Theory]
    [InlineData("select replace(name, 'a', 'z') from item")]
    [InlineData("select name from item where name not in ('insert', 'update', 'delete')")]
    [InlineData("with x as (select replace(name, 'a', 'z') as n from item) select n from x")]
    [InlineData("with x as (select name from item where name not in ('insert', 'update', 'delete')) select * from x")]
    public async Task A_query_that_only_reads_is_accepted(string sql) => Assert.Equal(3, Assert.Single((await Bench(sql)).Queries).Rows);

    [Theory]
    [InlineData("delete from item")]
    [InlineData("update item set price = 0")]
    [InlineData("insert into item(price) values (9)")]
    [InlineData("select * from item; delete from item")]
    [InlineData("delete from item; select * from item")]
    [InlineData("select 1 -- ; delete from item\n; delete from item")]
    [InlineData("with x as (select 1) delete from item")]
    [InlineData("with x as (select 1) insert into item(price) select * from x")]
    [InlineData("pragma user_version = 5")]
    [InlineData("explain select 1")]
    [InlineData("select 1 /*! ; */")]
    [InlineData("select * from item into outfile 'items.csv'")]
    [InlineData("  -- nothing here  ")]
    [InlineData("")]
    public async Task Anything_else_is_refused_before_any_query_runs(string sql)
    {
        var refused = await Assert.ThrowsAsync<ApiException>(() => Bench(sql));

        Assert.Equal(400, refused.Status);
        Assert.Equal(3L, Count());
    }

    [Theory]
    [InlineData("with x as (select 1) replace/**/into item(id, price) select 1, 999")]
    [InlineData("with x as (select 1) replace -- hi\ninto item(id, price) select 1, 999")]
    [InlineData("select * from item into/**/outfile '/tmp/items'")]
    [InlineData("select * from item into -- c\ndumpfile '/tmp/items'")]
    [InlineData("select \\Ninto outfile '/tmp/items'")] // \N is NULL to MariaDB, so the INTO touches it
    [InlineData("select \\Ninto dumpfile '/tmp/items'")]
    public async Task A_comment_does_not_hide_a_write_from_the_guard(string sql)
    {
        var refused = await Assert.ThrowsAsync<ApiException>(() => Bench(sql));

        Assert.Contains("only runs SELECT", refused.Message);
        Assert.Equal(3L, Count());
    }

    [Fact]
    public async Task A_connection_that_names_its_file_by_URI_is_still_only_read()
    {
        Run("create index ix_price on item(price)");
        var saved = db.Add("uri", "sqlite", $"Data Source=file:{file}");
        SqliteConnection.ClearAllPools();
        var before = File.ReadAllBytes(file);
        try
        {
            // Passes the text check and writes, unless the file is opened read-only.
            await Record.ExceptionAsync(() => db.BenchmarkAsync(saved.Id, "select * from pragma_optimize(0x10002)", CancellationToken.None));
            SqliteConnection.ClearAllPools();

            Assert.Equal(before, File.ReadAllBytes(file));
        }
        finally { db.Remove(saved.Id); }
    }

    [Fact]
    public async Task A_benchmark_never_creates_the_database_file()
    {
        SqliteConnection.ClearAllPools();
        File.Delete(file);

        await Assert.ThrowsAsync<ApiException>(() => Bench("select 1"));

        Assert.False(File.Exists(file));
    }

    [Theory]
    [InlineData("select id from item; -- old: x; select price from item", 1)]
    [InlineData("-- products; by price\nselect * from item", 1)]
    [InlineData("/* a; b */ select 1; select 2 -- the last", 2)]
    [InlineData("select 1 --1; delete from item", 1)]
    [InlineData("select '--', '/*' from item; select 2", 2)]
    public async Task A_semicolon_in_a_comment_does_not_split_a_query(string sql, int queries)
    {
        Assert.Equal(queries, (await Bench(sql)).Queries.Count);
        Assert.Equal(3L, Count());
    }

    [Fact]
    public async Task A_query_with_a_semicolon_inside_it_is_refused_and_says_so()
    {
        var refused = await Assert.ThrowsAsync<ApiException>(() => Bench("select * from item where name = 'a;b'"));

        Assert.Contains("';'", refused.Message);
        Assert.Equal(3L, Count());
    }

    [Fact]
    public async Task A_query_with_INTO_inside_a_string_is_refused_and_says_so()
    {
        var refused = await Assert.ThrowsAsync<ApiException>(() => Bench("select * from item where name = 'into'"));

        Assert.Contains("INTO is refused, even inside a string", refused.Message);
        Assert.Equal(3L, Count());
    }

    [Fact]
    public async Task A_warning_names_only_the_table()
    {
        var warnings = await Warnings("select * from item left join tag on tag.item_id > item.price");

        Assert.Contains(warnings, w => w.StartsWith("Full scan of tag:"));
        Assert.DoesNotContain(warnings, w => w.Contains("LEFT-JOIN"));
        Assert.Empty(await Warnings("select * from (values (1), (2), (3))"));
    }

    [Fact]
    public async Task At_most_five_queries_are_compared()
    {
        var refused = await Assert.ThrowsAsync<ApiException>(() => Bench(string.Join(";", Enumerable.Repeat("select 1", 6))));

        Assert.Contains("5", refused.Message);
        Assert.Equal(5, (await Bench(string.Join(";", Enumerable.Repeat("select 1", 5)))).Queries.Count);
    }

    [Fact]
    public async Task A_query_the_database_rejects_says_why()
    {
        var refused = await Assert.ThrowsAsync<ApiException>(() => Bench("select * from no_such_table"));

        Assert.Equal(400, refused.Status);
        Assert.Contains("no_such_table", refused.Message);
    }

    [ServerFact("PG_TEST_POSTGRES")]
    public Task PostgreSql_is_benchmarked_read_only() => AgainstServer("postgres", Environment.GetEnvironmentVariable("PG_TEST_POSTGRES")!,
        t => $"create function {t}_side() returns int language plpgsql as $$ begin insert into {t} values (99, 99); return 1; end $$");

    [ServerFact("PG_TEST_MYSQL")]
    public Task MySql_is_benchmarked_read_only() => AgainstServer("mysql", Environment.GetEnvironmentVariable("PG_TEST_MYSQL")!,
        t => $"create function {t}_side() returns int deterministic modifies sql data begin insert into {t} values (99, 99); return 1; end");

    async Task AgainstServer(string provider, string connectionString, Func<string, string> function)
    {
        var t = "bench_" + Guid.NewGuid().ToString("N")[..8];
        var saved = db.Add(t, provider, connectionString);
        async Task<QueryResult> Server(string sql)
        {
            var result = await db.QueryAsync(saved.Id, sql, 500, CancellationToken.None);
            Assert.Null(result.Error);
            return result;
        }
        try
        {
            await Server($"create table {t}(id int primary key, price int)");
            await Server($"insert into {t} values (1, 1), (2, 2), (3, 3)");
            await Server(function(t));

            var result = await db.BenchmarkAsync(saved.Id, $"select * from {t} where id = 2; select * from {t} where price = 2 order by id + 0", CancellationToken.None);

            Assert.All(result.Queries, q => Assert.Equal(1, q.Rows));
            Assert.Empty(result.Queries[0].Warnings);
            Assert.Contains(result.Queries[1].Warnings, w => w.StartsWith($"Full scan of {t}:"));
            Assert.Contains(result.Queries[1].Warnings, w => w.Contains("sorted"));
            var explained = await db.ExplainConsoleAsync(saved.Id, $"select * from {t} where price = 2", CancellationToken.None);
            Assert.Contains(explained.Warnings!, w => w.StartsWith($"Full scan of {t}:"));

            // Comments as this server reads them: what is inside one neither splits nor hides.
            var commented = provider == "mysql"
                ? $"select id from {t} # one; select 2\n where id = 1 -- and; this"
                : $"select id from {t} /* one /* nested; */ still; */ where id = 1 --and; this";
            Assert.Equal(1, Assert.Single((await db.BenchmarkAsync(saved.Id, commented, CancellationToken.None)).Queries).Rows);
            var hidden = provider == "mysql" ? "into # c\n outfile" : "into/**/";
            await Assert.ThrowsAsync<ApiException>(() => db.BenchmarkAsync(saved.Id, $"select * from {t} {hidden} '/tmp/{t}'", CancellationToken.None));

            // A function that writes, called from a SELECT: the server refuses it, and nothing is written.
            var refused = await Assert.ThrowsAsync<ApiException>(() => db.BenchmarkAsync(saved.Id, $"select {t}_side()", CancellationToken.None));
            Assert.Equal(400, refused.Status);
            Assert.Equal(3L, Convert.ToInt64((await Server($"select count(*) from {t}")).Sets[0].Rows[0][0]));
        }
        finally
        {
            await db.QueryAsync(saved.Id, $"drop function {t}_side", 1, CancellationToken.None);
            await db.QueryAsync(saved.Id, $"drop table {t}", 1, CancellationToken.None);
            db.Remove(saved.Id);
        }
    }
}
