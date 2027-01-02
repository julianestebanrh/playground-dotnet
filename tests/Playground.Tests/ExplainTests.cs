using System.Data.Common;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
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
    public async Task Explaining_on_a_project_with_no_database_does_not_create_one()
    {
        File.Delete(Database);

        var result = await ConsoleExplain("select 1");

        Assert.NotEmpty(Assert.Single(result.Sets).Rows);
        Assert.False(File.Exists(Database));
    }

    [Theory]
    [InlineData("select * from item; -- note")]
    [InlineData("select * from item; /* note; more */")]
    [InlineData("-- first\nselect * from item -- ; delete from item")]
    public async Task A_statement_with_comments_around_it_is_explained(string sql)
    {
        Assert.Contains("item", Text(Assert.Single((await ConsoleExplain(sql)).Sets)));
    }

    [Theory]
    [InlineData("select 1; /* x */ delete from item")]
    [InlineData("select 1; -- x\ndelete from item")]
    public async Task A_second_statement_behind_a_comment_is_still_refused(string sql)
    {
        var error = await Assert.ThrowsAsync<ApiException>(() => ConsoleExplain(sql));

        Assert.StartsWith("Only a single", error.Message);
        Assert.Equal(2L, Sql("select count(*) from item"));
    }

    // Nothing listens there: getting as far as connecting means the statement was accepted.
    [Fact]
    public async Task A_leading_MySql_hash_comment_is_not_taken_for_the_statement()
    {
        var saved = db.Add("hash-" + name, "mysql", "Server=127.0.0.1;Port=1;User ID=u;Password=p;Database=d");
        try
        {
            var error = await Assert.ThrowsAsync<ApiException>(() => ConsoleExplain("# note\nselect 1", saved.Id));

            Assert.DoesNotContain("Only a single", error.Message);
        }
        finally { db.Remove(saved.Id); }
    }

    [Theory]
    [InlineData("")]
    [InlineData("  -- only a comment")]
    public async Task Blank_sql_is_refused(string sql)
    {
        var error = await Assert.ThrowsAsync<ApiException>(() => ConsoleExplain(sql));

        Assert.StartsWith("Only a single", error.Message);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("oracle")]
    public async Task A_captured_query_without_a_provider_that_has_plans_is_refused(string? provider)
    {
        var target = provider is null ? null : new QueryTarget(provider, null, null, null, null);

        var refused = await Assert.ThrowsAsync<ApiException>(() => Explain(Request("select 1") with { Target = target }));

        Assert.Equal(400, refused.Status);
        Assert.Equal("Plans of a program's queries are available for SQLite, PostgreSQL, MySQL and SQL Server.", refused.Message);
    }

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
        var queries = await Capture("Microsoft.Data.Sqlite", "10.0.0", """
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
        var sql = queries.Single();
        Assert.Contains("ix_price", Text(await Explain(Captured(sql))));
    }

    [Fact]
    public async Task Only_the_first_of_a_repeated_query_carries_what_its_plan_needs_and_never_too_much()
    {
        var queries = await Capture("Microsoft.Data.Sqlite", "10.0.0", """
            using var conn = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=data.db").Profile();
            conn.Open();
            void Run(string sql, int parameters, object value)
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = sql;
                for (var i = 0; i < parameters; i++)
                {
                    var p = cmd.CreateParameter();
                    p.ParameterName = "$p" + i;
                    p.Value = value;
                    cmd.Parameters.Add(p);
                }
                cmd.ExecuteScalar();
            }
            for (var i = 0; i < 3; i++) Run("select id from item where price > $p0", 1, i);
            Run("select $p0 || $p1 || $p2 || $p3 || $p4", 5, new string('x', 1900));
            Run("select id from item where price > $p0 -- " + new string('x', 4000), 1, 1);
            """);

        Assert.Equal(5, queries.Count);
        Assert.Equal(JsonValueKind.Object, queries[0].GetProperty("target").ValueKind);
        Assert.Equal(JsonValueKind.Array, queries[0].GetProperty("args").ValueKind);
        Assert.All(queries.Skip(1).Take(2), q => Assert.Equal(JsonValueKind.Null, q.GetProperty("target").ValueKind));
        Assert.All(queries.Skip(1).Take(2), q => Assert.Equal(JsonValueKind.Null, q.GetProperty("args").ValueKind));
        // 9500 characters of values: more than a query's plan is worth carrying around. Where it ran still is,
        // so the person is told why there is no plan instead of being offered no button.
        Assert.Equal(JsonValueKind.Object, queries[3].GetProperty("target").ValueKind);
        Assert.Equal(JsonValueKind.Null, queries[3].GetProperty("args").ValueKind);
        // A text that had to be shortened cannot be explained, so its values are not worth carrying either.
        Assert.EndsWith("…", queries[4].GetProperty("text").GetString());
        Assert.Equal(JsonValueKind.Object, queries[4].GetProperty("target").ValueKind);
        Assert.Equal(JsonValueKind.Null, queries[4].GetProperty("args").ValueKind);
    }

    [Theory]
    [InlineData("postgres", "Host=127.0.0.1;Port={0};Database=shop;Username=u;Password=p;Timeout=60")]
    [InlineData("mysql", "Server=127.0.0.1;Port={0};Database=shop;User ID=u;Password=p;Connection Timeout=60")]
    public async Task A_server_query_uses_the_saved_connection_that_points_where_it_ran(string provider, string template)
    {
        using var silent = new TcpListener(IPAddress.Loopback, 0); // accepts and never answers
        silent.Start();
        var port = ((IPEndPoint)silent.LocalEndpoint).Port.ToString();
        var saved = db.Add("silent-" + name, provider, string.Format(template, port));
        db.PlanTimeout = TimeSpan.FromSeconds(1);
        try
        {
            ExplainRequest At(string server, string? onPort, string database) =>
                new("select 1", new QueryTarget(provider, server, onPort, database, null), [], 0);

            // Matched, so it tries to connect and gives up.
            var error = await Assert.ThrowsAsync<ApiException>(() => Explain(At("127.0.0.1", port, "shop")));
            Assert.Contains("in time", error.Message);

            foreach (var elsewhere in new[] { At("127.0.0.2", port, "shop"), At("127.0.0.1", "1", "shop"), At("127.0.0.1", port, "other") })
                Assert.Contains("Databases panel", (await Assert.ThrowsAsync<ApiException>(() => Explain(elsewhere))).Message);
        }
        finally { db.Remove(saved.Id); }
    }

    [Theory]
    [InlineData("postgres", "Host=nowhere.invalid;Database=shop;Username=u", "5432")]
    [InlineData("mysql", "Server=nowhere.invalid;Database=shop;User ID=u", "3306")]
    public async Task A_port_left_out_means_the_usual_one(string provider, string connectionString, string usual)
    {
        var saved = db.Add("default-" + name, provider, connectionString);
        try
        {
            var error = await Assert.ThrowsAsync<ApiException>(() =>
                Explain(new("select 1", new QueryTarget(provider, "nowhere.invalid", usual, "shop", null), [], 0)));

            Assert.DoesNotContain("Databases panel", error.Message);
        }
        finally { db.Remove(saved.Id); }
    }

    // SQL Server names the port inside the server: "host,1433".
    [Fact]
    public async Task A_SqlServer_query_uses_the_saved_connection_that_points_where_it_ran()
    {
        using var silent = new TcpListener(IPAddress.Loopback, 0); // accepts and never answers
        silent.Start();
        var port = ((IPEndPoint)silent.LocalEndpoint).Port.ToString();
        var saved = db.Add("silent-" + name, "sqlserver", $"Server=127.0.0.1,{port};Database=shop;User ID=u;Password=p;Connect Timeout=60");
        db.PlanTimeout = TimeSpan.FromSeconds(1);
        try
        {
            foreach (var server in (string[])[$"127.0.0.1,{port}", $"tcp:127.0.0.1, {port}"])
                Assert.Contains("in time", (await Assert.ThrowsAsync<ApiException>(() => Explain(AtSqlServer(server, "shop")))).Message);
            // The program may spell the database in another case than the saved connection.
            Assert.Contains("in time", (await Assert.ThrowsAsync<ApiException>(() => Explain(AtSqlServer($"127.0.0.1,{port}", "SHOP")))).Message);

            foreach (var elsewhere in new[] { AtSqlServer($"127.0.0.2,{port}", "shop"), AtSqlServer("127.0.0.1,1", "shop"),
                AtSqlServer($"127.0.0.1,{port}", "other"), AtSqlServer("127.0.0.1", "shop") })
                Assert.Contains("Databases panel", (await Assert.ThrowsAsync<ApiException>(() => Explain(elsewhere))).Message);
        }
        finally { db.Remove(saved.Id); }
    }

    [Fact]
    public async Task A_SqlServer_connection_that_names_no_database_matches_where_its_queries_ran()
    {
        var saved = db.Add("nodb-" + name, "sqlserver", "Server=127.0.0.1,1;User ID=u;Password=p;Connect Timeout=1");
        try
        {
            var error = await Assert.ThrowsAsync<ApiException>(() => Explain(AtSqlServer("127.0.0.1,1", "master")));

            Assert.DoesNotContain("Databases panel", error.Message);
        }
        finally { db.Remove(saved.Id); }
    }

    [Fact]
    public async Task A_SqlServer_command_with_a_parameter_the_driver_rejects_is_still_listed()
    {
        var queries = await Capture("Microsoft.Data.SqlClient", "8.0.0", """
            using var conn = new Microsoft.Data.SqlClient.SqlConnection("Server=127.0.0.1,1;Database=shop;User ID=u;Password=p;Connect Timeout=1").Profile();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "select @u";
            cmd.Parameters.Add(new Microsoft.Data.SqlClient.SqlParameter("@u", 1u));
            try { cmd.ExecuteScalar(); } catch (System.Exception) { }
            """);

        Assert.Equal("select @u", Assert.Single(queries).GetProperty("text").GetString());
    }

    // Without a database in it, a connection string lands on the login's own, which is what the query then says.
    // One that does name it goes first: here the other one's password is wrong.
    [ServerFact("PG_TEST_SQLSERVER")]
    public async Task A_SqlServer_connection_that_names_no_database_is_asked_on_the_one_the_query_ran_on()
    {
        var builder = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("PG_TEST_SQLSERVER")!);
        var database = "plan_db_" + Guid.NewGuid().ToString("N")[..8];
        await using var conn = new Microsoft.Data.SqlClient.SqlConnection(builder.ConnectionString);
        await conn.OpenAsync();
        async Task Server(string text)
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = text;
            await cmd.ExecuteNonQueryAsync();
        }
        await Server($"create database {database}");
        var saved = new List<string>();
        try
        {
            await Server($"create table {database}.dbo.item(id int primary key)");
            var target = new QueryTarget("sqlserver", builder.DataSource, null, database, null);
            var request = new ExplainRequest("select * from item", target, [], 0);
            builder.Remove("Initial Catalog");
            saved.Add(db.Add("nodb-" + name, "sqlserver", builder.ConnectionString).Id);

            Assert.Contains("on item", Text(await Explain(request)));

            db.Remove(saved[0]);
            saved.Clear();
            var wrong = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(builder.ConnectionString) { Password = "x" };
            saved.Add(db.Add("wrong-" + name, "sqlserver", wrong.ConnectionString).Id);
            builder.InitialCatalog = database;
            saved.Add(db.Add("named-" + name, "sqlserver", builder.ConnectionString).Id);

            Assert.Contains("on item", Text(await Explain(request)));
        }
        finally
        {
            foreach (var id in saved) db.Remove(id);
            await Server($"drop database {database}");
        }
    }

    // SqlClient reports a database as the program wrote it. A server with a case-sensitive collation can hold both
    // "shop" and "Shop", so the plan is asked on the name the query ran on, however the saved connection spells it.
    [Fact]
    public void A_SqlServer_database_saved_in_another_case_is_asked_as_the_query_spelled_it()
    {
        var server = name + ".invalid";
        var saved = new List<string>();
        void Save(string login, string database) => saved.Add(db.Add($"{login}-{name}", "sqlserver",
            $"Server={server};{database}User ID={login};Password=p").Id);
        (string Login, string Database) AskedOn(string database)
        {
            var asked = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(
                db.SavedSqlServer(new QueryTarget("sqlserver", server, null, database, null)));
            return (asked.UserID, asked.InitialCatalog);
        }
        try
        {
            Save("anywhere", "");
            Save("upper", "Database=Shop;");
            // The one that names the database goes before the one that names none.
            Assert.Equal(("upper", "shop"), AskedOn("shop"));

            Save("lower", "Database=shop;");
            // An exact name wins, whichever was saved first.
            Assert.Equal(("upper", "Shop"), AskedOn("Shop"));
            Assert.Equal(("lower", "shop"), AskedOn("shop"));
            Assert.Equal(("upper", "SHOP"), AskedOn("SHOP"));
            Assert.Equal(("anywhere", "other"), AskedOn("other"));
        }
        finally
        {
            foreach (var id in saved) db.Remove(id);
        }
    }

    static ExplainRequest AtSqlServer(string server, string database) =>
        new("select 1", new QueryTarget("sqlserver", server, null, database, null), [], 0);

    // A named instance without a port is found by name, not on 1433.
    [Theory]
    [InlineData("nowhere.invalid", "nowhere.invalid,1433", true)]
    [InlineData("NOWHERE.invalid,1433", "nowhere.invalid", true)]
    [InlineData(@"nowhere.invalid\one", @"nowhere.invalid\ONE", true)]
    [InlineData(@"nowhere.invalid\one", @"nowhere.invalid\one,1433", false)]
    [InlineData(@"nowhere.invalid\one", "nowhere.invalid", false)]
    public async Task A_SqlServer_port_left_out_means_the_usual_one(string savedServer, string ranOn, bool matches)
    {
        var saved = db.Add("default-" + name, "sqlserver", $"Server={savedServer};Database=shop;User ID=u;Password=p;Connect Timeout=1");
        db.PlanTimeout = TimeSpan.FromSeconds(1);
        try
        {
            var error = await Assert.ThrowsAsync<ApiException>(() => Explain(AtSqlServer(ranOn, "shop")));

            Assert.Equal(!matches, error.Message.Contains("Databases panel"));
            Assert.DoesNotContain("Plans of a program", error.Message);
        }
        finally { db.Remove(saved.Id); }
    }

    [Theory]
    [InlineData("Server=broken;Connect Timeout=abc")]
    [InlineData("Server=broken;Connect Timeout=99999999999999999999")]
    [InlineData("Server=broken;No Such Key=1")]
    public async Task A_broken_SqlServer_connection_does_not_block_the_ones_after_it(string broken)
    {
        var saved = new[] { db.Add("broken-" + name, "sqlserver", broken),
            db.Add("good-" + name, "sqlserver", "Server=127.0.0.1,1;Database=shop;User ID=u;Password=p;Connect Timeout=1") };
        try
        {
            var error = await Assert.ThrowsAsync<ApiException>(() => Explain(AtSqlServer("127.0.0.1,1", "shop")));

            Assert.DoesNotContain("Databases panel", error.Message);
        }
        finally { foreach (var connection in saved) db.Remove(connection.Id); }
    }

    // A name and a type are written into what is sent, so only a plain variable name and a known type are taken.
    [Theory]
    [InlineData("@id int; drop table t --", "Int32")]
    [InlineData("@a b", "Int32")]
    [InlineData("", "Int32")]
    [InlineData("@id", "Object")]
    [InlineData("@id", "int; drop table t --")]
    [InlineData("@id", null)]
    public async Task A_SqlServer_parameter_that_cannot_be_declared_is_refused_before_connecting(string parameter, string? type)
    {
        var saved = db.Add("declare-" + name, "sqlserver", "Server=127.0.0.1,1;Database=shop;User ID=u;Password=p;Connect Timeout=1");
        try
        {
            var request = AtSqlServer("127.0.0.1,1", "shop") with { Args = [new QueryArg(parameter, "Int32", type, "1")], ParamCount = 1 };

            var error = await Assert.ThrowsAsync<ApiException>(() => Explain(request));

            Assert.StartsWith("No plan can be asked for with this query's parameter", error.Message);
        }
        finally { db.Remove(saved.Id); }
    }

    // No server is needed: a command that fails is traced too.
    [Fact]
    public async Task A_SqlServer_command_says_where_it_ran_and_never_its_credentials()
    {
        var query = (await Capture("Microsoft.Data.SqlClient", "8.0.0", """
            using var conn = new Microsoft.Data.SqlClient.SqlConnection(
                "Server=127.0.0.1,1;Database=shop;User ID=unseen_login;Password=p;Connect Timeout=1").Profile();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "select 1";
            try { cmd.ExecuteScalar(); } catch (System.InvalidOperationException) { }
            """)).Single();

        var target = Captured(query).Target!;
        Assert.Equal(new QueryTarget("sqlserver", "127.0.0.1,1", null, "shop", null), target);
        Assert.DoesNotContain("unseen_login", query.GetRawText());
        Assert.DoesNotContain("Password", query.GetRawText());
    }

    // What SaveChanges of EF Core sends to SQL Server: a header of SET lines, then one statement per change.
    const string Header = "SET IMPLICIT_TRANSACTIONS OFF;\r\nSET NOCOUNT ON;\r\n";

    const string Merge = "MERGE [item] USING (\r\nVALUES (1, 0)) AS i ([price], _Position) ON 1=0\r\n"
        + "WHEN NOT MATCHED THEN\r\nINSERT ([price])\r\nVALUES (i.[price])\r\nOUTPUT INSERTED.[id], i._Position;";

    // Nothing listens there: what fails to connect got past the checks, and what is refused was sent nowhere.
    async Task<string> AskNowhere(string provider, string sql)
    {
        var saved = db.Add("changes-" + name, "sqlserver", "Server=127.0.0.1,1;Database=shop;User ID=u;Password=p;Connect Timeout=1");
        db.PlanTimeout = TimeSpan.FromSeconds(1);
        try
        {
            var request = AtSqlServer("127.0.0.1,1", "shop") with { Sql = sql };
            if (provider != "sqlserver") request = request with { Target = request.Target! with { Provider = provider, File = Database } };
            return (await Assert.ThrowsAsync<ApiException>(() => Explain(request))).Message;
        }
        finally { db.Remove(saved.Id); }
    }

    [Theory]
    [InlineData(Header + "INSERT INTO [item] ([price])\r\nOUTPUT INSERTED.[id]\r\nVALUES (1);")]
    [InlineData(Header + Merge)]
    [InlineData("SET NOCOUNT ON;\nUPDATE [item] SET [price] = 1\nOUTPUT 1\nWHERE [id] = 1;\nDELETE FROM [item]\nOUTPUT 1\nWHERE [id] = 2;\n")]
    [InlineData("SET NOCOUNT ON;\nUPDATE [a;b] SET [c] = N'x; exec y' WHERE [id] = 1;")]
    public async Task What_SaveChanges_sends_to_SqlServer_is_asked_for(string sql)
    {
        var error = await AskNowhere("sqlserver", sql);

        Assert.DoesNotContain("can be explained", error);
        Assert.DoesNotContain("Databases panel", error);
    }

    [Theory]
    [InlineData("sqlserver", Header)]
    [InlineData("sqlserver", Header + "SELECT @@ROWCOUNT;")]
    [InlineData("sqlserver", Header + "exec sp_who;")]
    [InlineData("sqlserver", Header + "DECLARE @inserted0 TABLE ([id] int);\r\n" + Merge)]
    [InlineData("sqlserver", Header + "UPDATE [item] SET [price] = 1; set showplan_xml off; delete from [item];")]
    [InlineData("sqlserver", Header + "DELETE FROM [item]; drop table [item];")]
    [InlineData("sqlserver", "SET NOCOUNT ON; SET SHOWPLAN_XML OFF; delete from [item]")]
    [InlineData("sqlserver", "SET NOCOUNT OFF;\ndelete from [item]")]
    [InlineData("sqlserver", "set ansi_nulls on; delete from [item]")]
    [InlineData("sqlserver", Merge)] // only as SaveChanges sends it
    [InlineData("sqlite", Header + "delete from item;")]
    [InlineData("postgres", Header + "delete from item;")]
    [InlineData("mysql", Header + "delete from item;")]
    public async Task What_is_not_a_change_of_SaveChanges_stays_refused(string provider, string sql)
    {
        Assert.Contains("can be explained", await AskNowhere(provider, sql));
    }

    [Fact]
    public async Task A_change_that_reaches_another_server_or_was_cut_short_stays_refused()
    {
        var other = await AskNowhere("sqlserver", Header + "DELETE FROM openquery(other, 'select 1');");
        var cut = await AskNowhere("sqlserver", Header + "INSERT INTO [item] ([price]) VALUES (@p0), (@p…");

        Assert.StartsWith("OPENQUERY", other);
        Assert.Contains("too long", cut);
    }

    [Fact]
    public async Task The_console_does_not_explain_what_SaveChanges_sends()
    {
        var error = await Assert.ThrowsAsync<ApiException>(() => ConsoleExplain(Header + "delete from item;"));

        Assert.StartsWith("Only a single", error.Message);
    }

    // SaveChanges sends a batch of inserts as one command with the values of every row. No server is needed here.
    [Fact]
    public async Task A_SqlServer_command_is_listed_with_the_names_and_types_of_many_parameters()
    {
        var query = (await Capture("Microsoft.Data.SqlClient", "8.0.0", """
            using var conn = new Microsoft.Data.SqlClient.SqlConnection("Server=127.0.0.1,1;Database=shop;Connect Timeout=1").Profile();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "select 1";
            void Add(string name, object value)
            {
                var p = cmd.CreateParameter();
                p.ParameterName = name;
                p.Value = value;
                cmd.Parameters.Add(p);
            }
            for (var i = 0; i < 168; i++) Add("@p" + i, i);
            Add("@long", new string('x', 9000));
            Add("@bytes", new byte[] { 1 });
            try { cmd.ExecuteScalar(); } catch (System.InvalidOperationException) { }
            """)).Single();

        var captured = Captured(query);
        Assert.Equal(170, captured.Args!.Count);
        Assert.Equal(170, captured.ParamCount);
        Assert.Equal(new QueryArg("@p1", null, "Int32", null), captured.Args[1]);
        Assert.Equal("Binary", captured.Args[169].DbType);
    }

    [UnixFact("takes read access away with Unix file modes")]
    [UnsupportedOSPlatform("windows")]
    public async Task An_unreadable_saved_database_neither_blocks_the_others_nor_crashes()
    {
        var outside = Directory.CreateTempSubdirectory("pg-saved-").FullName;
        var locked = Directory.CreateDirectory(Path.Combine(outside, "locked")).FullName;
        var good = Path.Combine(outside, "good.db");
        File.Copy(Database, good);
        var hidden = Path.Combine(locked, "hidden.db");
        var saved = new[] { db.Add("locked-" + name, "sqlite", $"Data Source={hidden}"), db.Add("open-" + name, "sqlite", $"Data Source={good}") };
        File.SetUnixFileMode(locked, UnixFileMode.None);
        try
        {
            Assert.Contains("ix_price", Text(await Explain(Request("select * from item where price > 1", good))));
            await Assert.ThrowsAsync<ApiException>(() => Explain(Request("select 1", hidden)));
        }
        finally
        {
            File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            foreach (var connection in saved) db.Remove(connection.Id);
            Directory.Delete(outside, true);
        }
    }

    [Fact]
    public async Task The_record_of_queries_already_sent_is_bounded()
    {
        var queries = await Capture("Microsoft.Data.Sqlite", "10.0.0", """
            using var conn = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=data.db").Profile();
            conn.Open();
            void Run(int n)
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = $"select {n}";
                cmd.ExecuteScalar();
            }
            for (var i = 0; i <= 1000; i++) Run(i);
            Run(1000);
            Run(0);
            """);

        Assert.Equal(1003, queries.Count);
        Assert.All(queries.Take(1001), q => Assert.Equal(JsonValueKind.Object, q.GetProperty("target").ValueKind));
        Assert.Equal(JsonValueKind.Null, queries[1001].GetProperty("target").ValueKind); // still remembered
        Assert.Equal(JsonValueKind.Object, queries[1002].GetProperty("target").ValueKind); // the oldest was let go
    }

    [Theory]
    [InlineData("postgres", "Host=127.0.0.1;Port={0};Database=shop;Username=u;Password=p;Timeout=60")]
    [InlineData("mysql", "Server=127.0.0.1;Port={0};Database=shop;User ID=u;Password=p;Connection Timeout=60")]
    public async Task A_connect_given_up_on_does_not_outlive_the_wait_for_long(string provider, string template)
    {
        using var silent = new TcpListener(IPAddress.Loopback, 0); // accepts and never answers
        silent.Start();
        var port = ((IPEndPoint)silent.LocalEndpoint).Port.ToString();
        var saved = db.Add("hung-" + name, provider, string.Format(template, port));
        db.PlanTimeout = TimeSpan.FromSeconds(1);
        try
        {
            var explaining = Explain(new("select 1", new QueryTarget(provider, "127.0.0.1", port, "shop", null), [], 0));
            using var accepted = await silent.AcceptSocketAsync().WaitAsync(TimeSpan.FromSeconds(10));
            await Assert.ThrowsAsync<ApiException>(() => explaining);

            // Whatever the driver sent is read away; the end of it is the driver hanging up.
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var buffer = new byte[4096];
            try { while (await accepted.ReceiveAsync(buffer, SocketFlags.None, limit.Token) > 0) { } }
            catch (SocketException) { } // reset rather than closed: hung up all the same
            catch (OperationCanceledException) { Assert.Fail("the abandoned connect was still open 10 seconds later"); }
        }
        finally { db.Remove(saved.Id); }
    }

    [Theory]
    [InlineData("postgres", "Host=x;Timeout=60", "Timeout")]
    [InlineData("postgres", "Host=x;Timeout=0", "Timeout")]
    [InlineData("mysql", "Server=x;Connection Timeout=60", "Connection Timeout")]
    [InlineData("mysql", "Server=x;Connection Timeout=0", "Connection Timeout")]
    [InlineData("sqlserver", "Server=x;Connect Timeout=60", "Connect Timeout")]
    [InlineData("sqlserver", "Server=x;Connect Timeout=0", "Connect Timeout")]
    public void The_connect_limit_lets_the_wait_give_up_first(string provider, string connectionString, string key)
    {
        var bounded = new DbConnectionStringBuilder
        {
            ConnectionString = DbService.ConnectingWithin(provider, connectionString, TimeSpan.FromSeconds(1)),
        };

        // Equal limits race, and the driver winning answers with its own words instead of "did not answer in time".
        Assert.Equal("2", bounded[key].ToString());
    }

    [Theory]
    [InlineData("select * from item where price > @p", "not a number", true)]
    [InlineData("select * from no_such_table where price > @p", "1", false)]
    public async Task Only_a_failure_the_database_did_not_report_is_written_down(string sql, string value, bool written)
    {
        var log = new StringWriter();
        var previous = Console.Error;
        Console.SetError(log);
        try { await Assert.ThrowsAsync<ApiException>(() => Explain(Request(sql, args: new QueryArg("@p", "Int32", null, value)))); }
        finally { Console.SetError(previous); }

        // With the type and where it was thrown, which the message shown to the person leaves out.
        if (written) Assert.Contains("System.FormatException", log.ToString());
        else Assert.DoesNotContain("SqliteException", log.ToString());
    }

    Task<QueryResult> ConsoleExplain(string sql, string? id = null) => db.ExplainConsoleAsync(id ?? $"sqlite:{name}", sql, CancellationToken.None);

    [Theory]
    [InlineData("select 1; delete from item")]
    [InlineData("insert into item(price) values (3); delete from item")]
    [InlineData("-- note\nselect 1;\ndelete from item;")]
    [InlineData("analyze delete from item")]
    [InlineData("/* a */ analyze delete from item")]
    [InlineData("explain delete from item")]
    [InlineData("pragma user_version=5")]
    [InlineData("attach database 'a.db' as a")]
    [InlineData("delete from item /*!x*/")]
    [InlineData("drop table item")]
    public async Task The_console_explain_refuses_anything_but_one_statement_and_runs_nothing(string sql)
    {
        var refused = await Assert.ThrowsAsync<ApiException>(() => ConsoleExplain(sql));

        Assert.Equal(400, refused.Status);
        Assert.Equal(2L, Sql("select count(*) from item"));
    }

    [Fact]
    public async Task The_console_explain_shows_the_plan_for_a_project_and_for_a_saved_database()
    {
        var saved = db.Add(name, "sqlite", $"Data Source={Database}");
        try
        {
            foreach (var id in (string?[])[null, saved.Id])
            {
                var plan = Assert.Single((await ConsoleExplain("-- by price\nselect * from item where price > 1;", id)).Sets);
                Assert.Equal("QUERY PLAN", Assert.Single(plan.Columns).Name);
                Assert.Contains("ix_price", Text(plan));
            }
        }
        finally { db.Remove(saved.Id); }
    }

    [Fact]
    public async Task The_console_explain_says_when_there_are_no_steps()
    {
        var plan = Assert.Single((await ConsoleExplain("insert into item(price) values (3);")).Sets);

        Assert.Equal("SQLite reports no steps for this statement.", Text(plan));
        Assert.Equal(2L, Sql("select count(*) from item"));
    }

    [Fact]
    public async Task The_console_explain_works_before_the_project_has_a_database_file()
    {
        SqliteConnection.ClearAllPools();
        File.Delete(Database);

        Assert.Single((await ConsoleExplain("-- Ctrl/⌘ + Enter runs the selection\nselect 1 as hello;")).Sets);
    }

    [ServerFact("PG_TEST_POSTGRES")]
    public Task PostgreSql_plans_are_asked_for_without_running_anything() => AgainstServer(
        "postgres", Environment.GetEnvironmentVariable("PG_TEST_POSTGRES")!, "Npgsql", "10.0.0", "Npgsql.NpgsqlConnection",
        cs => new Npgsql.NpgsqlConnection(cs),
        t => [$"create function {t}_side() returns int language plpgsql as $$ begin insert into {t}_hit values (1); return 1; end $$"]);

    [ServerFact("PG_TEST_MYSQL")]
    public Task MySql_plans_are_asked_for_without_running_anything() => AgainstServer(
        "mysql", Environment.GetEnvironmentVariable("PG_TEST_MYSQL")!, "MySqlConnector", "3.0.0", "MySqlConnector.MySqlConnection",
        cs => new MySqlConnector.MySqlConnection(cs),
        t => [$"create function {t}_side() returns int deterministic modifies sql data begin insert into {t}_hit values (1); return 1; end"]);

    // Under SHOWPLAN SQL Server answers a command with parameters (sp_executesql) with no plan at all, so they are
    // declared in front of the query instead. A type declared wrong is a compile error there.
    [ServerFact("PG_TEST_SQLSERVER")]
    public async Task SqlServer_plans_of_captured_queries_are_asked_for_without_running_anything()
    {
        var connectionString = Environment.GetEnvironmentVariable("PG_TEST_SQLSERVER")!;
        var t = "plan_" + Guid.NewGuid().ToString("N")[..8];
        await using var conn = new Microsoft.Data.SqlClient.SqlConnection(connectionString);
        await conn.OpenAsync();
        async Task<object?> Server(string text)
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = text;
            return await cmd.ExecuteScalarAsync();
        }
        await Server($"create table {t}(id int primary key, price int, name nvarchar(20))");
        await Server($"insert into {t} values (1, 1, 'a'), (2, 2, 'b')");
        var saved = db.Add(t, "sqlserver", connectionString);
        try
        {
            var queries = await Capture("Microsoft.Data.SqlClient", "8.0.0", $$""""
                using System.Data;
                using Microsoft.Data.SqlClient;

                using var conn = new SqlConnection("""{{connectionString}}""").Profile();
                conn.Open();
                using var cmd = conn.CreateCommand();
                void Add(string name, object value, DbType? type = null)
                {
                    var p = cmd.CreateParameter();
                    p.ParameterName = name;
                    if (type is { } t) p.DbType = t;
                    p.Value = value;
                    cmd.Parameters.Add(p);
                }
                // A name without "@", as Dapper gives it, and one of every type.
                Add("id", 1);
                Add("@text", "a");
                Add("@long", 1L);
                Add("@short", (short)1);
                Add("@byte", (byte)1);
                Add("@bit", true);
                Add("@decimal", 1.5m);
                Add("@double", 1.5d);
                Add("@single", 1.5f);
                Add("@guid", System.Guid.Empty);
                Add("@datetime", new System.DateTime(2026, 1, 2));
                Add("@offset", System.DateTimeOffset.UnixEpoch);
                Add("@time", System.TimeSpan.FromSeconds(1));
                Add("@none", System.DBNull.Value);
                Add("@ansi", "a", DbType.AnsiString);
                Add("@fixed", "a", DbType.StringFixedLength);
                Add("@ansifixed", "a", DbType.AnsiStringFixedLength);
                Add("@money", 1m, DbType.Currency);
                Add("@date", new System.DateTime(2026, 1, 2), DbType.Date);
                Add("@datetime2", new System.DateTime(2026, 1, 2), DbType.DateTime2);
                Add("@xml", "<a/>", DbType.Xml);
                Add("@binary", System.DBNull.Value, DbType.Binary);
                cmd.CommandText = "select id from {{t}} where id = @id and name <> @text";
                cmd.ExecuteScalar();
                """");
            var captured = Captured(queries.Single());
            Assert.Equal(22, captured.Args!.Count);

            Assert.Contains($"Clustered Index Seek on {t}", Text(await Explain(captured)));

            foreach (var write in (string[])[$"insert into {t} values (@id + 10, 1, @text)", $"update {t} set price = 9 where id = @id",
                $"delete from {t} where id = @id", $"with x as (select @id as n) delete from {t} where id in (select n from x)"])
                Assert.Contains(t, Text(await Explain(captured with { Sql = write })));
            // More than one statement, which only the server can tell.
            await Assert.ThrowsAsync<ApiException>(() => Explain(captured with { Sql = $"select 1 delete from {t} where id = @id" }));

            Assert.Equal("2 3", await Server($"select concat(count(*), ' ', sum(price)) from {t}"));
        }
        finally
        {
            db.Remove(saved.Id);
            await Server($"drop table {t}");
        }
    }

    /// <summary>Runs a real program against the server, then asks for plans of what it did and of writes.</summary>
    // The commands EF Core really builds: a batch of inserts (a MERGE with more parameters than other databases carry),
    // updates and deletes, alone and several in one SaveChanges.
    [ServerFact("PG_TEST_SQLSERVER")]
    public async Task What_SaveChanges_sends_is_explained_and_changes_nothing()
    {
        var connectionString = Environment.GetEnvironmentVariable("PG_TEST_SQLSERVER")!;
        var t = "plan_" + Guid.NewGuid().ToString("N")[..8];
        await using var conn = new Microsoft.Data.SqlClient.SqlConnection(connectionString);
        await conn.OpenAsync();
        async Task<object?> Server(string text)
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = text;
            return await cmd.ExecuteScalarAsync();
        }
        Task<object?> State() => Server($"select concat(count(*), ' ', sum(price), ' ', sum(stock), ' ', max(id)) from {t}");
        await Server($"create table {t}(id int identity primary key, name nvarchar(20) not null, price int not null, stock int not null)");
        var saved = db.Add(t, "sqlserver", connectionString);
        try
        {
            var queries = await Capture("Microsoft.EntityFrameworkCore.SqlServer", "10.0.0", $$""""
                using System.Linq;
                using Microsoft.EntityFrameworkCore;

                using var db = new Shop();
                db.AddRange(Enumerable.Range(1, 42).Select(i => new Item { Name = "a", Price = i, Stock = i }));
                db.SaveChanges();
                db.Add(new Item { Name = "b", Price = 1, Stock = 1 });
                db.SaveChanges();
                var items = db.Items.OrderBy(i => i.Id).ToList();
                items[0].Price++;
                db.SaveChanges();
                db.Remove(items[1]);
                db.SaveChanges();
                db.Add(new Item { Name = "c", Price = 2, Stock = 2 });
                items[2].Stock++;
                db.Remove(items[3]);
                db.SaveChanges();

                class Item { public int Id { get; set; } public string Name { get; set; } = ""; public int Price { get; set; } public int Stock { get; set; } }
                class Shop : DbContext
                {
                    public DbSet<Item> Items => Set<Item>();
                    protected override void OnConfiguring(DbContextOptionsBuilder o) => o.UseSqlServer("""{{connectionString}}""").UsePgProfiler();
                    protected override void OnModelCreating(ModelBuilder b) => b.Entity<Item>().ToTable("{{t}}");
                }
                """");
            var changes = queries.Where(q => q.GetProperty("text").GetString()!.Contains("SET NOCOUNT ON")).Select(Captured).ToList();
            Assert.Equal(5, changes.Count);
            var state = await State();

            var plans = new List<string>();
            foreach (var change in changes) plans.Add(Text(await Explain(change)));

            foreach (var plan in plans) Assert.Contains(t, plan);
            Assert.Contains("Index Merge", plans[0]);
            Assert.Contains("Index Insert", plans[1]);
            Assert.Contains("Update", plans[2]);
            Assert.Contains("Delete", plans[3]);
            foreach (var kind in (string[])["INSERT", "UPDATE", "DELETE"]) Assert.Contains(kind + " (statement ", plans[4]);
            // What only the server can tell: more than one statement without a ";" between them.
            var header = "SET NOCOUNT ON;\n";
            foreach (var other in (string[])[$"update {t} set price = 0 select 1", $"delete from {t} set showplan_xml off delete from {t}",
                $"delete from {t}; update {t} set price = 0 exec sp_who;", $"update {t} set price = 0 drop table {t};"])
                await Assert.ThrowsAsync<ApiException>(() => Explain(changes[3] with { Sql = header + other, Args = [], ParamCount = 0 }));
            Assert.Equal(state, await State());
        }
        finally
        {
            db.Remove(saved.Id);
            await Server($"drop table {t}");
        }
    }

    // Text from the browser after the header: the server is only asked for a plan, and nothing in it may run.
    [ServerFact("PG_TEST_SQLSERVER")]
    public async Task Nothing_after_the_header_of_SaveChanges_runs_on_SqlServer()
    {
        var connectionString = Environment.GetEnvironmentVariable("PG_TEST_SQLSERVER")!;
        var at = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(connectionString);
        var t = "plan_" + Guid.NewGuid().ToString("N")[..8];
        await using var conn = new Microsoft.Data.SqlClient.SqlConnection(connectionString);
        await conn.OpenAsync();
        async Task<object?> Server(string text)
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = text;
            return await cmd.ExecuteScalarAsync();
        }
        // The rows, and the identity and the sequence, which a rollback does not give back.
        Task<object?> State() => Server($"select concat(count(*), ' ', sum(n), ' ', ident_current('{t}'), ' ', "
            + $"(select cast(last_used_value as int) from sys.sequences where name = '{t}_sq')) from {t}");
        await Server($"create table {t}(id int identity primary key, n int not null); insert {t} values (1), (2); create sequence {t}_sq");
        var saved = db.Add(t, "sqlserver", connectionString);
        try
        {
            var state = await State();
            var request = AtSqlServer(at.DataSource, at.InitialCatalog);
            foreach (var text in (string[])[$"update {t} set n = next value for {t}_sq;", $"update {t} set n = 0; delete from {t};"])
                Assert.NotEmpty((await Explain(request with { Sql = "SET NOCOUNT ON;\n" + text })).Rows);
            foreach (var text in (string[])[$"delete from {t} dbcc checkident('{t}', reseed, 5000)", $"delete from {t} exec('delete from {t}')",
                $"insert into {t}(n) exec('set showplan_xml off; delete from {t}')", $"delete from {t} commit delete from {t}",
                $"delete from {t}; delete from {t} set showplan_xml off delete from {t}", $"delete from {t} truncate table {t}"])
                await Assert.ThrowsAsync<ApiException>(() => Explain(request with { Sql = "SET NOCOUNT ON;\n" + text }));
            Assert.Equal(state, await State());
        }
        finally
        {
            db.Remove(saved.Id);
            await Server($"drop table {t}; drop sequence {t}_sq");
        }
    }

    async Task AgainstServer(string provider, string connectionString, string package, string version, string type,
        Func<string, DbConnection> open, Func<string, string[]> function)
    {
        var t = "plan_" + Guid.NewGuid().ToString("N")[..8];
        await using var conn = open(connectionString);
        await conn.OpenAsync();
        async Task<object?> Server(string text)
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = text;
            return await cmd.ExecuteScalarAsync();
        }
        foreach (var statement in (string[])[$"create table {t}(id int primary key, price int)", $"insert into {t} values (1, 1), (2, 2)",
            $"create table {t}_hit(n int)", .. function(t)])
            await Server(statement);
        var saved = db.Add(t, provider, connectionString);
        try
        {
            var query = (await Capture(package, version, $$"""
                using var conn = new {{type}}("{{connectionString}}").Profile();
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "select id from {{t}} where id = @id";
                var id = cmd.CreateParameter();
                id.ParameterName = "@id";
                id.Value = 1;
                cmd.Parameters.Add(id);
                cmd.ExecuteScalar();
                """)).Single();
            var captured = Captured(query);

            Assert.NotEmpty((await Explain(captured)).Rows);

            foreach (var write in (string[])[$"insert into {t} values (3, 3)", $"update {t} set price = 9", $"delete from {t}"])
                Assert.NotEmpty((await Explain(captured with { Sql = write, Args = [], ParamCount = 0 })).Rows);
            // A function that writes, called from a query: a plan or the server's reason for none, but the function must
            // not run (counted below).
            var refused = await Record.ExceptionAsync(async () =>
                Assert.NotEmpty((await Explain(captured with { Sql = $"select {t}_side()", Args = [], ParamCount = 0 })).Rows));
            if (refused is not null) Assert.DoesNotContain("in time", Assert.IsType<ApiException>(refused).Message);
            // Npgsql cannot send this type, which must be reported like any other reason; MySqlConnector can.
            var unsigned = captured with { Args = [new QueryArg("@id", "UInt64", null, "1")] };
            if (provider == "postgres") Assert.Equal(400, (await Assert.ThrowsAsync<ApiException>(() => Explain(unsigned))).Status);
            else Assert.NotEmpty((await Explain(unsigned)).Rows);

            // The SQL console's Explain, on the same saved connection.
            foreach (var one in (string[])[$"select id from {t};", $"delete from {t}",
                $"with x as (select 1 as n) delete from {t} where id in (select n from x)",
                $"with x as (select 1 as n) update {t} set price = 9 where id in (select n from x)"])
                Assert.NotEmpty(Assert.Single((await db.ExplainConsoleAsync(saved.Id, one, CancellationToken.None)).Sets).Rows);
            await Assert.ThrowsAsync<ApiException>(() => db.ExplainConsoleAsync(saved.Id, $"select 1; delete from {t}", CancellationToken.None));

            Assert.Equal(2L, Convert.ToInt64(await Server($"select count(*) from {t}")));
            Assert.Equal(3L, Convert.ToInt64(await Server($"select sum(price) from {t}")));
            Assert.Equal(0L, Convert.ToInt64(await Server($"select count(*) from {t}_hit")));
        }
        finally
        {
            db.Remove(saved.Id);
            foreach (var statement in (string[])[$"drop function {t}_side", $"drop table {t}", $"drop table {t}_hit"]) await Server(statement);
        }
    }

    async Task<List<JsonElement>> Capture(string package, string version, string program)
    {
        var dir = projects.Dir(name);
        File.WriteAllText(Path.Combine(dir, "Program.cs"), program);
        File.WriteAllText(Path.Combine(dir, "app.csproj"), File.ReadAllText(Path.Combine(dir, "app.csproj"))
            .Replace("</Project>", $"<ItemGroup><PackageReference Include=\"{package}\" Version=\"{version}\" /></ItemGroup></Project>"));

        var events = new List<JsonElement>();
        await foreach (var ev in runner.Start(name, new RunOptions(null, 60, false)).Events.Reader.ReadAllAsync())
            events.Add(JsonSerializer.SerializeToElement(ev));
        return [.. events.Where(e => e.TryGetProperty("k", out var kind) && kind.GetString() == "sql").Select(e => e.GetProperty("d"))];
    }

    static ExplainRequest Captured(JsonElement query) =>
        query.Deserialize<ExplainRequest>(Net.Json)! with { Sql = query.GetProperty("text").GetString() };
}

/// <summary>Needs a real server: set the variable to a connection string for a throwaway database.</summary>
public sealed class ServerFactAttribute : FactAttribute
{
    public ServerFactAttribute(string variable)
    {
        if (Environment.GetEnvironmentVariable(variable) is null) Skip = $"Set {variable} to run against a server.";
    }
}
