using Playground.App.Core;
using Playground.App.Services;
using Xunit;

namespace Playground.Tests;

/// <summary>
/// A WITH can lead a write, so Benchmark looks for its words in the code only, and keeps refusing one whose quotes the
/// database may not read as Benchmark does. No server is needed: the text is all that is checked.
/// </summary>
public sealed class BenchmarkWithTests
{
    const string OnlyReads = "Benchmark only runs SELECT queries";

    static string Refusal(string provider, string sql)
    {
        var refused = Assert.Throws<ApiException>(() => DbService.Selects(provider, sql));
        Assert.Equal(400, refused.Status);
        Assert.StartsWith(OnlyReads, refused.Message);
        return refused.Message;
    }

    [Theory]
    [InlineData("sqlite")]
    [InlineData("postgres")]
    [InlineData("mysql")]
    [InlineData("sqlserver")]
    public void A_write_word_in_a_string_does_not_stop_a_WITH(string provider)
    {
        foreach (var sql in new[]
        {
            "with x as (select action from log) select * from x where action = 'delete'",
            "WITH x AS (SELECT 'insert' AS a, 'UPDATE' AS b) SELECT * FROM x",
            "with x as (select 'it''s an update' as note) select * from x",
            """with x as (select 1 as "update") select "update" from x""",
        })
            Assert.Equal(sql, Assert.Single(DbService.Selects(provider, sql)));
    }

    [Theory]
    [InlineData("postgres", "with x as (select $$delete$$ as a) select a from x")]
    [InlineData("postgres", "with x as (select $tag$ it's an insert $tag$ as a) select a from x")]
    [InlineData("postgres", "with x as (select E'update' as a) select a::text from x")]
    [InlineData("mysql", "with x as (select 1 as `delete`) select `delete` from x")]
    [InlineData("mysql", "with x as (select \"say \"\"update\"\"\" as a) select a from x")]
    [InlineData("mysql", "with x as (select 'costs $5 [update]' as a) select a from x")]
    [InlineData("mysql", "with x as (select 'q' as grade, 'FAQ q' as title, 'delete' as action) select * from x")]
    [InlineData("postgres", "with x as (select events_stats, 'delete' as action from log) select * from x")]
    [InlineData("sqlite", "with x as (select 1 as [update]) select [update] from x")]
    [InlineData("sqlite", "with x as (select 1 as `insert`) select `insert` from x")]
    [InlineData("sqlite", "with x as (select 'at 10:00 delete me@here #1 $2' as a) select a from x")]
    [InlineData("sqlite", @"with x as (select 'C:\delete' as a) select a from x")]
    [InlineData("sqlserver", "with x as (select 1 as [delete], 2 as [a]]update]) select * from x")]
    [InlineData("sqlserver", "with x as (select N'update' as a) select a from x")]
    public void Each_way_of_quoting_is_read_as_text(string provider, string sql) =>
        Assert.Equal(sql, Assert.Single(DbService.Selects(provider, sql)));

    [Theory]
    [InlineData("sqlite", "with x as (select 'a') delete from t", "delete")]
    [InlineData("sqlite", "with x as (select 1) insert into t select 'update' from x", null)]
    [InlineData("sqlite", "with x as (select 'delete') Update t set a = 1", "Update")]
    [InlineData("sqlite", "with x as (select 1) /* ' */ delete from t where a = ''", "delete")]
    [InlineData("postgres", "with d as (delete from t returning *) select * from d where a = 'x'", "delete")]
    [InlineData("postgres", "with x as (select $$a$$) update t set a = 1", "update")]
    [InlineData("postgres", "with x as (select 1) --\n delete from t", "delete")]
    [InlineData("mysql", "with x as (select `a`) delete from t", "delete")]
    [InlineData("mysql", "with x as (select 'a\\'b') update t set a = 1", "update")]
    [InlineData("sqlserver", "with x as (select [a] from t) delete from x where a = 'update'", "delete")]
    public void A_WITH_that_writes_is_refused_and_says_why(string provider, string sql, string? word)
    {
        var message = Refusal(provider, sql);

        // An INSERT is refused for its INTO, whatever else it says.
        if (word is not null) Assert.Contains($"this WITH could write: \"{word}\" is there outside strings and quoted names", message);
    }

    // Each of these is read by the database as a write, or can be, although a plain reading of the quotes hides it.
    [Theory]
    // standard_conforming_strings off: the backslash keeps the quote open.
    [InlineData("postgres", @"with x as (select '\''), d as (delete from t returning *) select ' ' from d")]
    // What continues an E'...' on the next line is read with its escapes.
    [InlineData("postgres", "with x as (select E'a'\n'\\''), d as (delete from t returning *) select ' ' from d")]
    // A no-break space is part of a name to PostgreSQL, so the "$$" after it opens nothing.
    [InlineData("postgres", "with x as (select 1 as a\u00a0$$), d as (delete from t returning *) select 1 as b$$ from d")]
    // "$1" and then "$$...$$".
    [InlineData("postgres", "with x as (select $1$$ ' $$), d as (delete from t returning *) select ' ' from d")]
    // A backtick is a character of operators there.
    [InlineData("postgres", "with x as (select 1 ` 2), d as (delete from t returning *) select 3 ` 4 from d")]
    // Writes on a connection of its own, which the read-only transaction does not reach.
    [InlineData("postgres", "with x as (select dblink_exec('dbname=d', 'delete from t')) select * from x")]
    [InlineData("postgres", "with x as (select pg_background_launch('delete from t')) select * from x")]
    // dblink_exec, spelled so that the text does not name it.
    [InlineData("postgres", "with x as (select U&\"d!0062link_exec\" UESCAPE '!'('dbname=d', 'delete from t')) select * from x")]
    // Each of these runs a string, which can put a name like that together.
    [InlineData("postgres", "with x as (select query_to_xml('select db' || 'link_exec(''d'', ''delete from t'')', true, false, '')) select * from x")]
    [InlineData("postgres", "with x as (select * from ts_stat('select db' || 'link_exec(''d'', ''delete from t'')')) select * from x")]
    [InlineData("postgres", "with x as (select ts_rewrite('a'::tsquery, 'select db' || 'link_exec(''d'', ''delete from t'')')) select * from x")]
    [InlineData("postgres", "with x as (select * from crosstab2('select db' || 'link_exec(''d'', ''delete from t'')')) select * from x")]
    [InlineData("postgres", "with x as (select * from connectby('t', 'a', 'b', 'delete', 0) as c(a int, b int, l int)) select * from x")]
    [InlineData("postgres", "with x as (select * from xpath_table('a', 'b', 't', '/c', 'delete') as c(a int, b text)) select * from x")]
    // To MySQL a DEL after "--" starts a comment too.
    [InlineData("mysql", "with x as (select 1) --\u007f '\ndelete from t where b = ''")]
    // sql_mode NO_BACKSLASH_ESCAPES: the backslash is an ordinary character.
    [InlineData("mysql", @"with x as (select 'a\') delete from t where b in ('', 'c')")]
    // sql_mode MSSQL of MariaDB: "[...]" is a name.
    [InlineData("mysql", "with x as (select 1 as [a']) delete from t where b = [c']")]
    [InlineData("mysql", "with x as (select q'[a']') delete from t where b = ''")]
    [InlineData("mysql", "with x as (select $$'$$) delete from t where b = ''")]
    // A SQLite variable of the TCL kind takes a quote as part of its name.
    [InlineData("sqlite", "with x as (select $a(')) delete from t where b = ''")]
    public void A_WITH_whose_quotes_cannot_be_trusted_is_refused_and_says_why(string provider, string sql)
    {
        var message = Refusal(provider, sql);

        Assert.Contains("cannot tell that this WITH only reads", message);
    }

    // Without a write word there is nothing to tell apart, whatever else is there.
    [Theory]
    [InlineData("postgres", @"with x as (select 'a\b' as a, $1 as b) select * from x")]
    [InlineData("mysql", @"with x as (select 'a\'b' as a) select * from x")]
    [InlineData("sqlite", "with x as (select :a as a) select * from x")]
    public void A_WITH_with_no_write_word_is_accepted_as_before(string provider, string sql) =>
        Assert.Equal(sql, Assert.Single(DbService.Selects(provider, sql)));
}
