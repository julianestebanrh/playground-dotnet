using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.Data.SqlClient;
using Playground.App.Core;

namespace Playground.App.Services;

/// <summary>
/// Plans on SQL Server. Under SHOWPLAN_XML it compiles a batch and runs none of it, and its answer names every
/// statement it found. That matters because it needs no ';' between statements, and has no read-only transaction:
/// "select 1 delete from t" is a SELECT and a DELETE to it. A benchmark only runs what this answer shows to be one
/// SELECT, after <see cref="CouldWrite"/> has read the words, and in a transaction that is rolled back.
/// </summary>
public sealed partial class DbService
{
    const string CouldChange =
        "Benchmark does not run a query that uses a sequence, a linked server, CLR code, an encrypted function or a "
        + "function that calls a procedure: repeating it could change data, and a rollback would not undo it.";

    // Reserved words that start or belong to something other than a query: none can name a column or a table unless
    // quoted. "use" also starts a query hint. "next value for" moves a sequence for good.
    [GeneratedRegex(@"(?<![\p{L}\p{Nd}_@#$])(?:insert|update|delete|truncate|create|alter|drop|exec|execute|grant|revoke|deny"
        + @"|begin|commit|rollback|save|revert|setuser|set|declare|use(?!\s+(?:hint|plan)(?![\p{L}\p{Nd}_]))|waitfor|kill|shutdown"
        + @"|dbcc|backup|restore|checkpoint|reconfigure|bulk|dump|load|if|while|break|continue|goto|return|print|raiserror"
        + @"|open|close|deallocate|writetext|updatetext|readtext|end\s+conversation|next\W+value\W+for)(?![\p{L}\p{Nd}_@#$])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex WritingWords();

    // Each sends text of its own to another server, which may run it while only the plan is being asked for.
    [GeneratedRegex(@"(?<![\p{L}_@#$])open(?:query|rowset|datasource)(?![\p{L}\p{Nd}_@#$])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OtherServer();

    [GeneratedRegex(@"(?<![\p{L}\p{Nd}_@#$])0x[0-9a-f]*", RegexOptions.IgnoreCase)]
    private static partial Regex HexNumber();

    static bool CouldWrite(string statement)
    {
        var code = WithoutComments("sqlserver", statement, codeOnly: true);
        // "select 1delete from t" is a number and a DELETE: the numbers are taken out first.
        code = Number().Replace(HexNumber().Replace(code, " "), " ");
        return WritingWords().IsMatch(code) || OtherServer().IsMatch(code);
    }

    Task<ResultSet> SqlServerPlan(string cs, string sql, bool readsOnly, CancellationToken ct)
    {
        // Never from the pool nor reconnected by the driver: a connection without the setting would run the statement.
        // For the same reason there is a transaction, which closing the connection rolls back.
        var own = new SqlConnectionStringBuilder(cs) { Pooling = false, ConnectRetryCount = 0 }.ConnectionString;
        return OnConnection("sqlserver", own, PlanTimeout, async (conn, driver) =>
        {
            await Exec(conn, "BEGIN TRANSACTION", driver);
            await Exec(conn, "SET SHOWPLAN_XML ON", driver);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            await using var reader = await cmd.ExecuteReaderAsync(driver);
            var documents = new List<XDocument>();
            do
                while (await reader.ReadAsync(driver)) documents.Add(XDocument.Parse(reader.GetString(0)));
            while (await reader.NextResultAsync(driver));
            return ShownPlan(documents, readsOnly);
        }, ct);
    }

    /// <summary>The plan of the one statement in the server's answer, which is refused when it is not what may be shown or run.</summary>
    internal static ResultSet ShownPlan(List<XDocument> documents, bool readsOnly)
    {
        var statements = documents.SelectMany(d => d.Descendants())
            .Where(e => e.Name.LocalName == "Statements" && e.Parent?.Name.LocalName == "Batch")
            .SelectMany(e => e.Elements()).ToList();
        var type = statements.Count == 1 ? (string?)statements[0].Attribute("StatementType") : null;
        var select = type is "SELECT" or "SELECT WITHOUT QUERY" or "XML SELECT" or "JSON SELECT";
        if (readsOnly ? !select : !(select || type is "SELECT INTO" or "INSERT" or "UPDATE" or "DELETE"))
            throw new ApiException(400, readsOnly ? OnlyReads : NoSingleStatement);
        if (readsOnly && CannotTellItOnlyReads(documents)) throw new ApiException(400, CouldChange);

        var lines = new List<object?[]>();
        foreach (var plan in statements[0].Elements().Where(e => e.Name.LocalName == "QueryPlan")) AddPlanLines(plan, 0, lines);
        if (lines.Count == 0) lines.Add(["SQL Server reports no steps for this statement."]);
        return new ResultSet([new Col("QUERY PLAN", "String")], lines, false, -1);
    }

    // The whole answer is read, which also holds what the functions of the query do. It does not hold what an
    // encrypted function or CLR code does, so a query that uses one of them is not known to only read.
    static bool CannotTellItOnlyReads(List<XDocument> documents)
    {
        var all = documents.SelectMany(d => d.Descendants()).ToList();
        // The functions whose statements the answer lists. An encrypted one has none, and neither has the call of a
        // recursive function to itself, which the outer call shows.
        var shown = all.Where(e => e.Name.LocalName == "UDF"
                && e.Elements().Any(s => s.Name.LocalName == "Statements" && s.HasElements))
            .Select(e => (string?)e.Attribute("ProcName")).ToHashSet(StringComparer.Ordinal);

        return all.Any(e => e.Name.LocalName switch
        {
            var name when name.StartsWith("Remote", StringComparison.Ordinal) => true,
            "UDF" => !shown.Contains((string?)e.Attribute("ProcName")),
            // A table function of a database, not of the server itself. A CLR one has no UDF of its own.
            "TableValuedFunction" => e.Elements().Any(o => o.Name.LocalName == "Object" && o.Attribute("Database") is not null
                && !shown.Contains($"{(string?)o.Attribute("Database")}.{(string?)o.Attribute("Schema")}.{(string?)o.Attribute("Table")}")),
            // Scalar functions and methods of types: the server's own types are CLR too.
            "CLRFunction" => (string?)e.Attribute("Assembly") != "Microsoft.SqlServer.Types",
            // An aggregate of a database is CLR. The server names its own in one of these two ways.
            "UDAggObject" => (string?)e.Attribute("Schema") != "sys"
                && !(e.Attribute("Schema") is null && ((string?)e.Attribute("Table"))?.StartsWith("sys.", StringComparison.Ordinal) == true),
            _ => (string?)e.Attribute("FunctionName") == "GetSequenceNext"
                || ((string?)e.Attribute("StatementType"))?.StartsWith("EXECUTE", StringComparison.Ordinal) == true,
        });
    }

    /// <summary>Each operator under <paramref name="element"/> as a line, its inputs indented under it.</summary>
    static void AddPlanLines(XElement element, int depth, List<object?[]> lines)
    {
        foreach (var child in element.Elements())
        {
            if (lines.Count >= 500) return;
            if (child.Name.LocalName != "RelOp")
            {
                AddPlanLines(child, depth, lines);
                continue;
            }
            var indent = new string(' ', depth * 3);
            lines.Add([indent + Operator(child)]);
            foreach (var predicate in OwnElements(child).Where(e => e.Name.LocalName == "Predicate"))
                if ((string?)predicate.Elements().FirstOrDefault()?.Attribute("ScalarString") is { } filter)
                    lines.Add([$"{indent}   where {Cut(ServerPrefix().Replace(filter, ""))}"]);
            AddPlanLines(child, depth + 1, lines);
        }
    }

    // What belongs to an operator itself, not to the ones it reads from.
    static IEnumerable<XElement> OwnElements(XElement element) => element.Elements()
        .Where(e => e.Name.LocalName != "RelOp")
        .SelectMany(e => OwnElements(e).Prepend(e));

    // "[database].[schema]." before a column: the table is enough.
    [GeneratedRegex(@"\[(?:[^\]]|\]\])*\]\.\[(?:[^\]]|\]\])*\]\.(?=\[)")]
    private static partial Regex ServerPrefix();

    static string Unbracketed(string name) => name is ['[', .., ']'] ? name[1..^1].Replace("]]", "]") : name;

    static string Operator(XElement relop)
    {
        var own = OwnElements(relop).ToList();
        var name = (string?)relop.Attribute("PhysicalOp") ?? "";
        var logical = (string?)relop.Attribute("LogicalOp") ?? "";
        var target = own.FirstOrDefault(e => e.Name.LocalName == "Object");

        if (own.Any(e => e.Name.LocalName == "IndexScan" && (string?)e.Attribute("Lookup") is "1" or "true")) name = "Key Lookup";
        else if (name is "Hash Match" or "Nested Loops" or "Merge Join") name = $"{name} ({logical})";
        else if (name == "Sort")
        {
            var by = own.Where(e => e.Name.LocalName == "OrderByColumn").Select(e =>
            {
                var column = (string?)e.Elements().FirstOrDefault()?.Attribute("Column") ?? "";
                if (column.StartsWith("Expr", StringComparison.Ordinal)) column = "a computed value";
                return (string?)e.Attribute("Ascending") is "0" or "false" ? column + " DESC" : column;
            });
            var kind = logical.Replace("TopN", "Top N").Replace("Distinct Sort", "Distinct").Replace("Sort", "").Trim();
            name = $"{(kind.Length > 0 ? kind + " " : "")}Sort by {string.Join(", ", by)}";
        }
        // A spool into an index is an index made for this query alone, over the table read below it. One that keeps the
        // rows of a recursive WITH (a "stack") is not.
        else if (name == "Index Spool" && !own.Any(e => e.Name.LocalName == "Spool" && (string?)e.Attribute("Stack") is "1" or "true"))
        {
            name = "Index Spool (temporary index)";
            target = relop.Descendants().FirstOrDefault(e => e.Name.LocalName == "Object" && e.Attribute("Table") is not null);
        }

        if (target?.Attribute("Table")?.Value is { } table)
        {
            var schema = Unbracketed((string?)target.Attribute("Schema") ?? "");
            name += $" on {(schema is "" or "dbo" ? "" : schema + ".")}{Unbracketed(table)}";
            if (target.Attribute("Index")?.Value is { } index) name += $", index {Unbracketed(index)}";
        }

        static double Number(XElement e, string attribute) =>
            double.TryParse((string?)e.Attribute(attribute), NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? n : 0;
        var rows = Number(relop, "EstimateRows");
        return string.Create(CultureInfo.InvariantCulture,
            $"{name}  (about {Math.Ceiling(rows):0} row{(Math.Ceiling(rows) == 1 ? "" : "s")}, cost {Number(relop, "EstimatedTotalSubtreeCost"):0.####})");
    }
}
