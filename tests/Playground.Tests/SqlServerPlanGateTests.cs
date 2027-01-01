using System.Reflection;
using System.Security;
using System.Xml.Linq;
using Playground.App.Core;
using Playground.App.Services;
using Xunit;

namespace Playground.Tests;

/// <summary>
/// What SQL Server's answer to SHOWPLAN_XML lets Explain show and Benchmark run, and the warnings of the plan shown.
/// No server is needed: the answers are written here, in the shape the code reads.
/// </summary>
public sealed class SqlServerPlanGateTests
{
    const string OnlyReads = "Benchmark only runs SELECT queries";
    const string OneStatement = "Only a single SELECT, INSERT, UPDATE or DELETE can be explained.";
    const string CouldChange = "Benchmark does not run a query that uses";
    const string NoSteps = "SQL Server reports no steps for this statement.";
    const string OnlyChanges = "After SET NOCOUNT ON";

    // ── the private members under test ──

    static T Private<T>(string method, params object?[] args) =>
        (T)typeof(DbService).GetMethod(method, BindingFlags.NonPublic | BindingFlags.Static)!
            .Invoke(null, BindingFlags.DoNotWrapExceptions, null, args, null)!;

    static ResultSet Shown(bool readsOnly, params string[] documents) =>
        Private<ResultSet>("ShownPlan", documents.Select(XDocument.Parse).ToList(), readsOnly, false);

    // What is shown of the writes of a SaveChanges.
    static ResultSet Changes(params string[] documents) =>
        Private<ResultSet>("ShownPlan", documents.Select(XDocument.Parse).ToList(), false, true);

    static bool CouldWrite(string statement) => Private<string?>("WritingRefusal", statement) is not null;

    static List<string> Warnings(ResultSet plan) => Private<List<string>>("PlanWarnings", "sqlserver", plan);

    // ── the server's answer ──

    static string Answer(params string[] statements) => Batches(string.Concat(statements));

    static string Batches(params string[] batches) =>
        "<ShowPlanXML xmlns=\"http://schemas.microsoft.com/sqlserver/2004/07/showplan\"><BatchSequence>"
        + string.Concat(batches.Select(b => $"<Batch><Statements>{b}</Statements></Batch>"))
        + "</BatchSequence></ShowPlanXML>";

    static string Statement(string? type, string inside = "") =>
        $"<StmtSimple{(type is null ? "" : $" StatementType=\"{type}\"")}>{inside}</StmtSimple>";

    static string Select(string inside = "") => Statement("SELECT", inside);

    static string Plan(string operators) => $"<QueryPlan>{operators}</QueryPlan>";

    static string RelOp(string physical, string inside = "", string? logical = null, string rows = "1", string cost = "0.5") =>
        $"<RelOp PhysicalOp=\"{physical}\" LogicalOp=\"{logical ?? physical}\" EstimateRows=\"{rows}\" EstimatedTotalSubtreeCost=\"{cost}\">{inside}</RelOp>";

    static string Table(string table, string? index = null, string schema = "[dbo]") =>
        $"<Object Database=\"[d]\" Schema=\"{schema}\" Table=\"{table}\"{(index is null ? "" : $" Index=\"{index}\"")} />";

    static string Scan(string physical, string table, string? index = null) =>
        RelOp(physical, $"<IndexScan>{Table(table, index)}</IndexScan>");

    static string Sort(string column, string logical = "Sort", string ascending = "1", string inside = "") =>
        RelOp("Sort", $"<Sort><OrderBy><OrderByColumn Ascending=\"{ascending}\"><ColumnReference Column=\"{column}\" />"
            + $"</OrderByColumn></OrderBy>{inside}</Sort>", logical);

    static string Udf(string name, params string[] statements) =>
        $"<UDF ProcName=\"{name}\">{(statements.Length == 0 ? "" : $"<Statements>{string.Concat(statements)}</Statements>")}</UDF>";

    static string[] Lines(ResultSet result) => [.. result.Rows.Select(r => (string)r[0]!)];

    static void Refused(string message, bool readsOnly, params string[] documents)
    {
        var refused = Assert.Throws<ApiException>(() => Shown(readsOnly, documents));

        Assert.Equal(400, refused.Status);
        Assert.StartsWith(message, refused.Message);
    }

    // ── which statement may be shown or run ──

    [Theory]
    [InlineData("SELECT")]
    [InlineData("SELECT WITHOUT QUERY")]
    [InlineData("XML SELECT")]
    [InlineData("JSON SELECT")]
    public void One_select_is_shown_and_benchmarked(string type)
    {
        var answer = Answer(Statement(type, Plan(Scan("Clustered Index Seek", "[t]"))));

        foreach (var readsOnly in (bool[])[true, false])
            Assert.StartsWith("Clustered Index Seek on t", Assert.Single(Lines(Shown(readsOnly, answer))));
    }

    [Theory]
    [InlineData("SELECT INTO")]
    [InlineData("INSERT")]
    [InlineData("UPDATE")]
    [InlineData("DELETE")]
    public void One_write_is_explained_and_never_benchmarked(string type)
    {
        var answer = Answer(Statement(type, Plan(RelOp("Table " + type))));

        Refused(OnlyReads, true, answer);
        Assert.StartsWith("Table " + type, Assert.Single(Lines(Shown(false, answer))));
    }

    [Theory]
    [InlineData("TRUNCATE TABLE")]
    [InlineData("EXECUTE PROC")]
    [InlineData("CREATE TABLE")]
    [InlineData("DROP OBJECT")]
    [InlineData("SET ON/OFF")]
    [InlineData("ASSIGN")]
    [InlineData("DECLARE CURSOR")]
    [InlineData("COND WITH QUERY")]
    [InlineData("COMMIT TRANSACTION")]
    [InlineData("USE DATABASE")]
    [InlineData("select")]
    [InlineData("")]
    [InlineData(null)]
    public void Any_other_statement_is_neither_shown_nor_run(string? type)
    {
        var answer = Answer(Statement(type));

        Refused(OnlyReads, true, answer);
        Refused(OneStatement, false, answer);
    }

    // Explain shows one only among the writes of a SaveChanges.
    [Fact]
    public void A_merge_alone_is_neither_shown_nor_run()
    {
        Refused(OnlyReads, true, Answer(Statement("MERGE")));
        Refused(OneStatement, false, Answer(Statement("MERGE")));
    }

    [Theory]
    [InlineData("SELECT", "SELECT")]
    [InlineData("SELECT", "DELETE")]
    [InlineData("DELETE", "SELECT")]
    [InlineData("SELECT", "COMMIT TRANSACTION")]
    [InlineData("INSERT", "INSERT")]
    public void Several_statements_are_refused_wherever_the_answer_lists_them(string first, string second)
    {
        string[][] answers =
        [
            [Answer(Statement(first), Statement(second))],
            [Batches(Statement(first), Statement(second))],
            [Answer(Statement(first)), Answer(Statement(second))],
        ];

        foreach (var answer in answers)
        {
            Refused(OnlyReads, true, answer);
            Refused(OneStatement, false, answer);
        }
    }

    [Fact]
    public void An_answer_with_no_statement_is_refused()
    {
        foreach (var documents in (string[][])[[], [Answer()]])
        {
            Refused(OnlyReads, true, documents);
            Refused(OneStatement, false, documents);
        }
    }

    // ── the writes of a SaveChanges ──

    [Theory]
    [InlineData("INSERT")]
    [InlineData("UPDATE")]
    [InlineData("DELETE")]
    [InlineData("MERGE")]
    public void One_write_of_a_SaveChanges_is_shown_without_a_heading(string type) =>
        Assert.StartsWith("Table " + type, Assert.Single(Lines(Changes(Answer(Statement(type, Plan(RelOp("Table " + type))))))));

    [Fact]
    public void Several_writes_of_a_SaveChanges_are_shown_wherever_the_answer_lists_them()
    {
        var first = Statement("DELETE", Plan(RelOp("Table Delete")));
        var second = Statement("MERGE", Plan(RelOp("Table Merge")));

        foreach (var documents in (string[][])[[Answer(first, second)], [Batches(first, second)], [Answer(first), Answer(second)]])
        {
            var lines = Lines(Changes(documents));

            Assert.Equal(4, lines.Length);
            Assert.Equal("DELETE (statement 1 of 2)", lines[0]);
            Assert.StartsWith("   Table Delete", lines[1]);
            Assert.Equal("MERGE (statement 2 of 2)", lines[2]);
            Assert.StartsWith("   Table Merge", lines[3]);
        }
    }

    [Theory]
    [InlineData("SELECT")]
    [InlineData("SELECT WITHOUT QUERY")]
    [InlineData("SELECT INTO")]
    [InlineData("TRUNCATE TABLE")]
    [InlineData("EXECUTE PROC")]
    [InlineData("DROP OBJECT")]
    [InlineData("SET ON/OFF")]
    [InlineData("ASSIGN")]
    [InlineData("COMMIT TRANSACTION")]
    [InlineData("insert")]
    [InlineData(null)]
    public void Anything_but_a_write_among_them_refuses_them_all(string? type)
    {
        var write = Statement("UPDATE", Plan(RelOp("Table Update")));

        foreach (var answer in (string[])[Answer(Statement(type)), Answer(Statement(type), write), Answer(write, Statement(type))])
        {
            var refused = Assert.Throws<ApiException>(() => Changes(answer));

            Assert.Equal(400, refused.Status);
            Assert.StartsWith(OnlyChanges, refused.Message);
        }
    }

    [Fact]
    public void An_answer_with_no_write_is_refused()
    {
        foreach (var documents in (string[][])[[], [Answer()]])
            Assert.StartsWith(OnlyChanges, Assert.Throws<ApiException>(() => Changes(documents)).Message);
    }

    // ── what a single SELECT still hides ──

    public static TheoryData<string, string> CannotTell => new()
    {
        { "a sequence", Plan(RelOp("Compute Scalar", "<ScalarOperator><Intrinsic FunctionName=\"GetSequenceNext\" /></ScalarOperator>")) },
        { "a remote query", Plan(RelOp("Remote Query", "<RemoteQuery RemoteSource=\"far\" />")) },
        { "a remote scan below another operator", Plan(RelOp("Nested Loops", "<NestedLoops>" + RelOp("Remote Scan", "<RemoteScan />") + "</NestedLoops>")) },
        { "an encrypted function", Udf("[d].[dbo].[hidden]") },
        { "a function listed with no statements", "<UDF ProcName=\"[d].[dbo].[hidden]\"><Statements /></UDF>" },
        { "a hidden function beside a shown one", Udf("[d].[dbo].[open]", Select()) + Udf("[d].[dbo].[hidden]") },
        { "a hidden function inside a shown one", Udf("[d].[dbo].[open]", Select(Udf("[d].[dbo].[hidden]"))) },
        { "a function that calls a procedure", Udf("[d].[dbo].[f]", Statement("EXECUTE PROC")) },
        { "a function that runs a string", Udf("[d].[dbo].[f]", Statement("ASSIGN"), Statement("EXECUTE STRING")) },
        { "a procedure called two functions down", Udf("[d].[dbo].[f]", Select(Udf("[d].[dbo].[g]", Statement("EXECUTE PROC")))) },
    };

    [Theory]
    [MemberData(nameof(CannotTell))]
    public void A_select_whose_effects_cannot_be_told_is_explained_and_never_benchmarked(string what, string inside)
    {
        var answer = Answer(Select(inside));

        var refused = Record.Exception(() => Shown(true, answer));

        Assert.True(refused is ApiException { Status: 400 } && refused.Message.StartsWith(CouldChange), $"{what}: {refused?.Message ?? "accepted"}");
        Assert.NotEmpty(Shown(false, answer).Rows);
    }

    [Fact]
    public void What_cannot_be_told_in_a_later_document_counts_too()
    {
        // The statement is in the first document. The second lists none, only what it calls.
        var second = "<ShowPlanXML xmlns=\"http://schemas.microsoft.com/sqlserver/2004/07/showplan\">" + Udf("[d].[dbo].[hidden]") + "</ShowPlanXML>";

        Refused(CouldChange, true, Answer(Select()), second);
    }

    [Fact]
    public void Functions_whose_statements_are_listed_and_only_read_are_benchmarked()
    {
        var table = Udf("[d].[dbo].[rows]", Statement("INSERT"), Statement("RETURN"));
        // The call of a recursive function to itself is listed empty: the outer one shows what it does.
        var recursive = Udf("[d].[dbo].[rec]", Statement("ASSIGN", Udf("[d].[dbo].[rec]")), Statement("RETURN"));

        Assert.Equal([NoSteps], Lines(Shown(true, Answer(Select(table + recursive)))));
    }

    // ── the words, read before anything is sent ──

    [Theory]
    [InlineData("select 1 delete from t")]
    [InlineData("select 1 DeLeTe from t")]
    [InlineData("select 1 insert into t values (1)")]
    [InlineData("select 1 update t set a = 1")]
    [InlineData("select 1 truncate table t")]
    [InlineData("select 1 create table x(a int)")]
    [InlineData("select 1 alter table t add a int")]
    [InlineData("select 1 drop table t")]
    [InlineData("select 1 exec('delete from t')")]
    [InlineData("select 1 execute sp_who")]
    [InlineData("select 1 grant select on t to u")]
    [InlineData("select 1 commit")]
    [InlineData("select 1 rollback")]
    [InlineData("select 1 begin tran")]
    [InlineData("select 1 set showplan_xml off")]
    [InlineData("select 1 declare @a int")]
    [InlineData("select 1 use master")]
    [InlineData("select 1 waitfor delay '00:00:05'")]
    [InlineData("select 1 kill 55")]
    [InlineData("select 1 shutdown")]
    [InlineData("select 1 dbcc freeproccache")]
    [InlineData("select 1 backup database d to disk = 'x'")]
    [InlineData("select 1 reconfigure")]
    [InlineData("select 1 bulk insert t from 'x'")]
    [InlineData("select 1 if 1 = 1 select 2")]
    [InlineData("select 1 end conversation 'x'")]
    [InlineData("select next value for s")]
    [InlineData("select NEXT /* x */ VALUE\n FOR s")]
    [InlineData("select next\u0001value\u0001for s")]
    [InlineData("select * from openquery(other, 'delete from t')")]
    [InlineData("select * from OPENROWSET('MSOLEDBSQL', 'x', 'delete from t') a")]
    [InlineData("select * from opendatasource('MSOLEDBSQL', 'x').d.dbo.t")]
    // A number ends where a word can start.
    [InlineData("select 1delete from t")]
    [InlineData("select 1edelete from t")]
    [InlineData("select 1.5e3delete from t")]
    [InlineData("select $1delete from t")]
    [InlineData("select 0x1shutdown")]
    [InlineData("select 'a'delete from t")]
    [InlineData("select [a]delete from t")]
    // A comment ends where SQL Server ends it.
    [InlineData("select 1 -- x\r delete from t")]
    [InlineData("select 1 /* /* */ */ delete from t")]
    public void Words_that_could_write_are_seen(string sql) => Assert.True(CouldWrite(sql));

    [Theory]
    [InlineData("select [delete], \"update\" from t")]
    [InlineData("select [a]]delete] from t")]
    [InlineData("select * from t where name in ('commit', 'exec', 'openquery')")]
    [InlineData("select 1 -- delete from t")]
    [InlineData("select 1 /* /* */ delete from t */")]
    [InlineData("select updated_at, is_deleted, offset_set, execution, @delete, #drop, x$exec from t")]
    [InlineData("select * from t order by id offset 0 rows fetch next 2 rows only")]
    [InlineData("select case when id = 1 then 2 end from t")]
    [InlineData("select * from t option (use hint ('DISABLE_BATCH_MODE_ADAPTIVE_JOINS'))")]
    public void A_read_that_only_looks_like_a_write_is_not_one(string sql) => Assert.False(CouldWrite(sql));

    // ── the lines of the plan and their warnings ──

    static ResultSet PlanOf(string operators) => Shown(false, Answer(Select(Plan(operators))));

    [Theory]
    [InlineData("Table Scan", null)]
    [InlineData("Clustered Index Scan", "[PK_item]")]
    public void A_table_read_whole_is_warned_about(string physical, string? index)
    {
        var warning = Assert.Single(Warnings(PlanOf(Scan(physical, "[item]", index))));

        Assert.StartsWith("Full scan of item:", warning);
    }

    [Fact]
    public void Names_are_unbracketed_and_a_schema_other_than_dbo_is_kept()
    {
        var operators = RelOp("Table Scan", $"<TableScan>{Table("[order]]s]", schema: "[sales]")}</TableScan>");

        Assert.StartsWith("Full scan of sales.order]s:", Assert.Single(Warnings(PlanOf(operators))));
    }

    [Theory]
    [InlineData("Clustered Index Seek")]
    [InlineData("Index Seek")]
    [InlineData("Index Scan")]
    public void A_table_read_through_an_index_is_not_warned_about(string physical) =>
        Assert.Empty(Warnings(PlanOf(Scan(physical, "[item]", "[ix]"))));

    [Fact]
    public void A_lookup_of_the_other_columns_is_no_full_scan()
    {
        var operators = RelOp("Clustered Index Seek", $"<IndexScan Lookup=\"1\">{Table("[item]", "[PK_item]")}</IndexScan>");
        var plan = PlanOf(operators);

        Assert.StartsWith("Key Lookup on item, index PK_item", Assert.Single(Lines(plan)));
        Assert.Empty(Warnings(plan));
    }

    [Theory]
    [InlineData("Sort", "1", "price")]
    [InlineData("TopN Sort", "0", "price DESC")]
    [InlineData("Distinct Sort", "1", "price")]
    public void A_sort_is_warned_about_with_what_it_sorts_by(string logical, string ascending, string by)
    {
        var warning = Assert.Single(Warnings(PlanOf(Sort("price", logical, ascending))));

        Assert.StartsWith($"The rows are sorted by {by} without an index", warning);
    }

    [Fact]
    public void An_index_built_for_one_query_is_warned_about_on_the_table_it_reads()
    {
        var operators = RelOp("Index Spool", "<Spool>" + Scan("Clustered Index Scan", "[big]", "[PK_big]") + "</Spool>", "Eager Spool");

        var warnings = Warnings(PlanOf(operators));

        Assert.Contains(warnings, w => w.StartsWith("A temporary index is built on big "));
        Assert.Contains(warnings, w => w.StartsWith("Full scan of big:"));
    }

    [Fact]
    public void The_spool_of_a_recursive_query_is_not_warned_about() =>
        Assert.Empty(Warnings(PlanOf(RelOp("Index Spool", "<Spool Stack=\"1\" />", "Lazy Spool"))));

    [Fact]
    public void The_inputs_of_an_operator_are_indented_and_warned_about_once()
    {
        var join = RelOp("Hash Match",
            "<Hash>" + Scan("Table Scan", "[item]") + Scan("Table Scan", "[item]") + "</Hash>", "Inner Join", "3.2", "1.25");

        var plan = PlanOf(Sort("price", inside: join));

        var lines = Lines(plan);
        Assert.Equal(4, lines.Length);
        Assert.StartsWith("Sort by price  (", lines[0]);
        Assert.Equal("   Hash Match (Inner Join)  (about 4 rows, cost 1.25)", lines[1]);
        Assert.All(lines[2..], l => Assert.StartsWith("      Table Scan on item  (about 1 row,", l));
        // Indented lines are read too, and the table scanned twice is named once.
        Assert.Equal(2, Warnings(plan).Count);
    }

    [Fact]
    public void A_filter_is_listed_below_its_operator_and_is_not_taken_for_a_step()
    {
        var filter = SecurityElement.Escape("[d].[dbo].[item].[name]='Table Scan on nothing'");
        var operators = RelOp("Clustered Index Seek",
            $"<IndexScan>{Table("[item]")}<Predicate><ScalarOperator ScalarString=\"{filter}\" /></Predicate></IndexScan>");

        var plan = PlanOf(operators);

        Assert.Equal("   where [item].[name]='Table Scan on nothing'", Lines(plan)[1]);
        Assert.Empty(Warnings(plan));
    }

    // ── a plan longer than what is shown ──

    const string PlanCut = "… The plan is cut here: only its first 500 lines are shown.";

    // One line for each operator.
    static string Operators(int count) =>
        string.Concat(Enumerable.Repeat(Scan("Index Seek", "[item]", "[ix]"), count));

    [Fact]
    public void A_plan_of_500_lines_is_shown_whole()
    {
        var plan = PlanOf(Operators(500));

        Assert.Equal(500, plan.Rows.Count);
        Assert.False(plan.Truncated);
        Assert.DoesNotContain(PlanCut, Lines(plan));
        Assert.Empty(Warnings(plan));
    }

    [Theory]
    [InlineData(501)]
    [InlineData(900)]
    public void A_longer_plan_is_cut_and_says_so(int operators)
    {
        var plan = PlanOf(Operators(operators));

        var lines = Lines(plan);
        Assert.Equal(501, lines.Length);
        Assert.StartsWith("Index Seek on item", lines[499]);
        Assert.Equal(PlanCut, lines[500]);
        Assert.True(plan.Truncated);
        // A scan or a sort may be further down, so the plan is not said to have none.
        Assert.StartsWith("Only the first 500 lines of the plan", Assert.Single(Warnings(plan)));
    }

    [Fact]
    public void A_filter_that_does_not_fit_cuts_the_plan()
    {
        var filtered = RelOp("Index Seek",
            $"<IndexScan>{Table("[item]")}<Predicate><ScalarOperator ScalarString=\"[x]=(1)\" /></Predicate></IndexScan>");

        var plan = PlanOf(Operators(499) + filtered);

        Assert.Equal(PlanCut, Lines(plan)[500]);
        Assert.DoesNotContain(Lines(plan), l => l.Contains("where"));
        Assert.True(plan.Truncated);
    }

    // Each write takes two lines: its header and one operator.
    static string[] Writes(int count) =>
        [.. Enumerable.Repeat(Statement("INSERT", Plan(Operators(1))), count)];

    [Fact]
    public void The_writes_of_a_SaveChanges_that_fit_are_shown_whole()
    {
        var plan = Changes(Answer(Writes(250)));

        Assert.Equal(500, plan.Rows.Count);
        Assert.False(plan.Truncated);
    }

    [Fact]
    public void A_SaveChanges_cut_before_all_its_writes_says_so()
    {
        var plan = Changes(Answer(Writes(300)));

        var lines = Lines(plan);
        Assert.Equal(501, lines.Length);
        Assert.Equal("INSERT (statement 250 of 300)", lines[498]);
        Assert.Equal(PlanCut, lines[500]);
        Assert.True(plan.Truncated);
    }
}
