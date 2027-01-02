using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.Data.SqlClient;
using Playground.App.Core;

namespace Playground.App.Services;

/// <summary>
/// Plans on SQL Server. Under SHOWPLAN_XML it compiles a batch and runs none of it, and its answer names every
/// statement it found. That matters because it needs no ';' between statements, and has no read-only transaction:
/// "select 1 delete from t" is a SELECT and a DELETE to it. The one statement that could end the mode,
/// "SET SHOWPLAN_XML OFF", it refuses unless it is alone in its batch. A benchmark only runs what this answer shows to be one
/// SELECT, after <see cref="WritingRefusal"/> has read the words, and in a transaction that is rolled back. It runs
/// nothing at all on a server where CLR code can run, because the answer does not show every call into it.
/// </summary>
public sealed partial class DbService
{
    const string CouldChange =
        "Benchmark does not run a query that uses a sequence, a linked server, an encrypted function or a function "
        + "that calls a procedure: repeating it could change data, and a rollback would not undo it.";

    // CLR code can do anything, and a plan leaves no trace of it in a statement such as "set @r = dbo.clr()" of a
    // function, or in a cast into a CLR type.
    const string NoBenchmarkWithClr =
        "Benchmark is not available on a SQL Server with \"clr enabled\": a plan does not show every call into CLR "
        + "code, so it cannot tell that a query only reads. Explain still works.";

    // Azure SQL Database (engine edition 5) reports the option on, but runs no assembly of a user.
    const string ClrRuns =
        "SELECT CASE CAST(SERVERPROPERTY('EngineEdition') AS int) WHEN 5 THEN 0 ELSE CAST(value_in_use AS int) END "
        + "FROM sys.configurations WHERE name = 'clr enabled'";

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

    const string SendsItsOwnText =
        "OPENQUERY, OPENROWSET and OPENDATASOURCE send text of their own to another server, so no plan is asked for them.";

    // The lines EF Core's SaveChanges puts in front of its writes, as it writes them.
    [GeneratedRegex(@"\A(?:SET IMPLICIT_TRANSACTIONS OFF;\s+)?SET NOCOUNT ON;")]
    private static partial Regex SaveChangesHeader();

    [GeneratedRegex(@"\A(?:insert|update|delete|merge)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Change();

    const string OnlyChanges =
        "After SET NOCOUNT ON, as EF Core's SaveChanges sends it, only INSERT, UPDATE, DELETE and MERGE can be explained: "
        + "not a command that also reads rows back, as for a table declared with a trigger.";

    /// <summary>
    /// The writes of a SaveChanges without its header, or null when the text does not start with one. They may be
    /// several, each ended by ';': nothing runs under SHOWPLAN however many there are, and <see cref="ShownPlan"/>
    /// shows them only when the server says every one is a write.
    /// </summary>
    static string? SavedChanges(string? sql)
    {
        if (sql is null || SaveChangesHeader().Match(sql) is not { Success: true } header) return null;
        RefuseCutShort(sql);
        var changes = sql[header.Length..].Trim();
        // Strings and quoted names are left out of what is looked at, so what they say counts for nothing.
        var code = WithoutComments("sqlserver", changes, codeOnly: true);
        var statements = code.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (statements.Length == 0 || !statements.All(Change().IsMatch)) throw new ApiException(400, OnlyChanges);
        RefuseOtherServers(code);
        return changes;
    }

    static void RefuseOtherServers(string code)
    {
        if (OtherServer().IsMatch(code)) throw new ApiException(400, SendsItsOwnText);
    }

    [GeneratedRegex(@"(?<![\p{L}\p{Nd}_@#$])0x[0-9a-f]*", RegexOptions.IgnoreCase)]
    private static partial Regex HexNumber();

    [GeneratedRegex(@"\A@?[\p{L}\p{Nd}_@#$]+\z")]
    private static partial Regex VariableName();

    /// <summary>
    /// A captured query's parameters, declared in front of it. Sent as parameters they would travel as sp_executesql,
    /// for which SHOWPLAN answers with no plan. Only names and types are needed: the values are not sent.
    /// </summary>
    static string Declarations(List<QueryArg> args)
    {
        if (args.Count == 0) return "";
        var declared = args.Select(a =>
        {
            var name = a.Name ?? "";
            var type = a.DbType switch
            {
                "String" => "nvarchar(4000)", "StringFixedLength" => "nchar(4000)",
                "AnsiString" => "varchar(8000)", "AnsiStringFixedLength" => "char(8000)",
                "Boolean" => "bit", "Byte" => "tinyint", "Int16" => "smallint", "Int32" => "int", "Int64" => "bigint",
                "Single" => "real", "Double" => "float", "Decimal" => "decimal(38, 10)", "Currency" => "money",
                "Date" => "date", "Time" => "time", "DateTime" => "datetime", "DateTime2" => "datetime2",
                "DateTimeOffset" => "datetimeoffset", "Guid" => "uniqueidentifier", "Xml" => "xml",
                "Binary" => "varbinary(max)",
                _ => null,
            };
            // Both are written into the text, so nothing but a plain name and a type listed here gets there.
            if (type is null || !VariableName().IsMatch(name))
                throw new ApiException(400, $"No plan can be asked for with this query's parameter \"{name}\": its name or type is not supported.");
            return $"{(name.StartsWith('@') ? "" : "@")}{name} {type}";
        });
        return $"DECLARE {string.Join(", ", declared)};\n";
    }

    /// <summary>
    /// The saved connection that points where the query ran. One that names no database lands on its login's own,
    /// which the query then reported (or another, after "use"): it is asked on the one the query ran on. One that
    /// names that database goes first, then one that spells it in another case. Either is asked on the name the query
    /// reported: a server with a case-sensitive collation can hold both.
    /// </summary>
    internal string? SavedSqlServer(QueryTarget target)
    {
        var server = Address(target.Server ?? "");
        var here = All().Where(c => c.Provider == "sqlserver").Select(c => Readable(c.ConnectionString))
            .OfType<SqlConnectionStringBuilder>().Where(c => Address(c.DataSource) == server).ToList();
        var found = here.Find(c => c.InitialCatalog == target.Database)
            ?? here.Find(c => c.InitialCatalog.Equals(target.Database, StringComparison.OrdinalIgnoreCase))
            ?? here.Find(c => c.InitialCatalog.Length == 0);
        if (found is null) return null;
        found.InitialCatalog = target.Database ?? "";
        return found.ConnectionString;

        // SqlClient words a bad value its own ways. A connection that cannot be read matches nothing.
        static SqlConnectionStringBuilder? Readable(string connectionString)
        {
            try { return new SqlConnectionStringBuilder(connectionString); }
            catch (Exception e) when (e is ArgumentException or FormatException or OverflowException) { return null; }
        }
    }

    // "tcp:host, 1433" is ("HOST", "1433"). The usual port may be left out, but not of a named instance ("host\name"),
    // which is then found by its name.
    static (string Host, string Port) Address(string server)
    {
        var text = server.Trim();
        if (text.StartsWith("tcp:", StringComparison.OrdinalIgnoreCase)) text = text[4..];
        var comma = text.LastIndexOf(',');
        var host = (comma < 0 ? text : text[..comma]).Trim().ToUpperInvariant();
        return (host, comma >= 0 ? text[(comma + 1)..].Trim() : host.Contains('\\') ? "" : "1433");
    }

    /// <summary>Why the words of this statement keep a benchmark from running it, or null when they only read.</summary>
    static string? WritingRefusal(string statement)
    {
        var code = WithoutComments("sqlserver", statement, codeOnly: true);
        // "select 1delete from t" is a number and a DELETE: the numbers are taken out first.
        code = Number().Replace(HexNumber().Replace(code, " "), " ");
        if (OtherServer().IsMatch(code)) return SendsItsOwnText;
        if (WritingWords().Match(code) is not { Success: true } found) return null;
        var word = found.Value;
        // The two of several words, whatever is written between them.
        if (word.StartsWith("next", StringComparison.OrdinalIgnoreCase))
            return "Benchmark only runs SELECT queries, and \"next value for\" moves a sequence for good, which a rollback would not undo.";
        var several = word.StartsWith("end", StringComparison.OrdinalIgnoreCase);
        if (several) word = "end conversation";
        return $"Benchmark only runs SELECT queries, and SQL Server could read \"{word}\" here as part of another statement."
            + (several ? "" : $" If it is a name, quote it: [{word}].");
    }

    Task<ResultSet> SqlServerPlan(string cs, string sql, bool readsOnly, bool changes, CancellationToken ct)
    {
        // Never from the pool nor reconnected by the driver: a connection without the setting would run the statement.
        // For the same reason there is a transaction, which closing the connection rolls back.
        var own = new SqlConnectionStringBuilder(cs) { Pooling = false, ConnectRetryCount = 0 }.ConnectionString;
        return OnConnection("sqlserver", own, PlanTimeout, async (conn, driver) =>
        {
            if (readsOnly)
            {
                await using var clr = conn.CreateCommand();
                clr.CommandText = ClrRuns;
                if (await clr.ExecuteScalarAsync(driver) is not 0) throw new ApiException(400, NoBenchmarkWithClr);
            }
            await Exec(conn, "BEGIN TRANSACTION", driver);
            await Exec(conn, "SET SHOWPLAN_XML ON", driver);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            await using var reader = await cmd.ExecuteReaderAsync(driver);
            var documents = new List<XDocument>();
            do
                while (await reader.ReadAsync(driver)) documents.Add(XDocument.Parse(reader.GetString(0)));
            while (await reader.NextResultAsync(driver));
            return ShownPlan(documents, readsOnly, changes);
        }, ct);
    }

    const int PlanLines = 500;

    // Written in the plan itself, which is all that some of the places showing it read.
    static readonly string PlanCut = $"… The plan is cut here: only its first {PlanLines} lines are shown.";

    /// <summary>
    /// The plans in the server's answer, which is refused when it is not what may be shown or run: one statement, or
    /// for the writes of a SaveChanges any number of writes.
    /// </summary>
    static ResultSet ShownPlan(List<XDocument> documents, bool readsOnly, bool changes)
    {
        var statements = documents.SelectMany(d => d.Descendants())
            .Where(e => e.Name.LocalName == "Statements" && e.Parent?.Name.LocalName == "Batch")
            .SelectMany(e => e.Elements()).ToList();
        var types = statements.Select(s => (string?)s.Attribute("StatementType")).ToList();
        var type = types.Count == 1 ? types[0] : null;
        var select = type is "SELECT" or "SELECT WITHOUT QUERY" or "XML SELECT" or "JSON SELECT";
        var shown = changes
            ? types.Count > 0 && types.All(t => t is "INSERT" or "UPDATE" or "DELETE" or "MERGE")
            : readsOnly ? select : select || type is "SELECT INTO" or "INSERT" or "UPDATE" or "DELETE";
        if (!shown) throw new ApiException(400, changes ? OnlyChanges : readsOnly ? OnlyReads : NoSingleStatement);
        if (readsOnly && CannotTellItOnlyReads(documents)) throw new ApiException(400, CouldChange);

        var lines = new List<object?[]>();
        // One line more than is shown is written, so that the plan is seen to be cut.
        for (var i = 0; i < statements.Count && lines.Count <= PlanLines; i++)
        {
            var several = statements.Count > 1;
            if (several) lines.Add([$"{types[i]} (statement {i + 1} of {statements.Count})"]);
            foreach (var plan in statements[i].Elements().Where(e => e.Name.LocalName == "QueryPlan"))
                AddPlanLines(plan, several ? 1 : 0, lines);
        }
        if (lines.Count == 0) lines.Add(["SQL Server reports no steps for this statement."]);
        var cut = lines.Count > PlanLines;
        if (cut)
        {
            lines.RemoveRange(PlanLines, lines.Count - PlanLines);
            lines.Add([PlanCut]);
        }
        return new ResultSet([new Col("QUERY PLAN", "String")], lines, cut, -1);
    }

    // The whole answer is read, which also holds what the functions of the query do. An encrypted function is listed
    // there with no statements, so what it does cannot be told.
    static bool CannotTellItOnlyReads(List<XDocument> documents)
    {
        var all = documents.SelectMany(d => d.Descendants()).ToList();
        // The functions whose statements the answer lists. The call of a recursive function to itself has none either,
        // but the outer call shows it.
        var shown = all.Where(e => e.Name.LocalName == "UDF"
                && e.Elements().Any(s => s.Name.LocalName == "Statements" && s.HasElements))
            .Select(e => (string?)e.Attribute("ProcName")).ToHashSet(StringComparer.Ordinal);

        return all.Any(e => e.Name.LocalName.StartsWith("Remote", StringComparison.Ordinal)
            || e.Name.LocalName == "UDF" && !shown.Contains((string?)e.Attribute("ProcName"))
            || (string?)e.Attribute("FunctionName") == "GetSequenceNext"
            || ((string?)e.Attribute("StatementType"))?.StartsWith("EXECUTE", StringComparison.Ordinal) == true);
    }

    /// <summary>Each operator under <paramref name="element"/> as a line, its inputs indented under it.</summary>
    static void AddPlanLines(XElement element, int depth, List<object?[]> lines)
    {
        foreach (var child in element.Elements())
        {
            if (lines.Count > PlanLines) return;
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
