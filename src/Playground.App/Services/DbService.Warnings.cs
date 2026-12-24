using System.Text.RegularExpressions;

namespace Playground.App.Services;

/// <summary>What a plan says that costs time: a table read whole, an index built for one query, a sort.</summary>
public sealed partial class DbService
{
    // SQLite: "SCAN item" reads the table. "SCAN item USING INDEX ..." and virtual tables do not count.
    [GeneratedRegex(@"\ASCAN (?!CONSTANT ROW|SUBQUERY |\(|\d+-ROW VALUES )(?!.* (?:USING|VIRTUAL TABLE) )(.+?)(?: LEFT-JOIN)?\z")]
    private static partial Regex SqliteScan();

    [GeneratedRegex(@"\ASEARCH (.+?) USING AUTOMATIC ")]
    private static partial Regex SqliteTemporaryIndex();

    // A WITH or a subquery in FROM, which is then "scanned" although it is no table.
    [GeneratedRegex(@"\A(?:CO-ROUTINE|MATERIALIZE) (.+)\z")]
    private static partial Regex SqliteSubquery();

    [GeneratedRegex(@"\b(?:Seq Scan|Table scan) on (?!<)([^\s(]+)")]
    private static partial Regex ServerScan();

    [GeneratedRegex(@"\bSort Key: (.+)\z")]
    private static partial Regex PostgresSort();

    static List<string> PlanWarnings(string provider, ResultSet plan)
    {
        static string Scan(string table) => $"Full scan of {table}: every row is read. If the query filters or joins on one of its columns, an index there may help.";
        static string Sorted(string how) => $"The rows are sorted {how} without an index: one in that order would avoid the sort.";

        var warnings = new List<string>();
        var lines = plan.Rows.Select(r => (r[0] as string ?? "").Trim()).ToList();
        if (provider == "sqlite")
        {
            var subqueries = lines.Select(l => SqliteSubquery().Match(l)).Where(m => m.Success).Select(m => m.Groups[1].Value).ToHashSet();
            foreach (var line in lines)
            {
                if (SqliteScan().Match(line) is { Success: true } scan && !subqueries.Contains(scan.Groups[1].Value))
                    warnings.Add(Scan(scan.Groups[1].Value));
                else if (SqliteTemporaryIndex().Match(line) is { Success: true } index)
                    warnings.Add($"A temporary index is built on {index.Groups[1].Value} for this query alone: a permanent one on the joined or filtered column would avoid it.");
                else if (line.StartsWith("USE TEMP B-TREE FOR ", StringComparison.Ordinal))
                    warnings.Add(Sorted($"for {line["USE TEMP B-TREE FOR ".Length..]}"));
            }
        }
        else if (plan.Columns.FindIndex(c => c.Name.Equals("type", StringComparison.OrdinalIgnoreCase)) is var type and >= 0)
        {
            // MySQL's table of a plan: one row for each table it reads.
            var table = plan.Columns.FindIndex(c => c.Name.Equals("table", StringComparison.OrdinalIgnoreCase));
            var extra = plan.Columns.FindIndex(c => c.Name.Equals("Extra", StringComparison.OrdinalIgnoreCase));
            foreach (var row in plan.Rows)
            {
                var name = table < 0 ? "" : row[table] as string ?? "";
                if (row[type] as string == "ALL" && !name.StartsWith('<')) warnings.Add(Scan(name));
                if (extra >= 0 && (row[extra] as string)?.Contains("Using filesort", StringComparison.Ordinal) == true) warnings.Add(Sorted($"from {name}"));
            }
        }
        else
        {
            // PostgreSQL's plan, and MySQL's when it is set to answer with a tree.
            foreach (var line in lines)
            {
                if (ServerScan().Match(line) is { Success: true } scan) warnings.Add(Scan(scan.Groups[1].Value));
                if (PostgresSort().Match(line) is { Success: true } sort) warnings.Add(Sorted($"by {sort.Groups[1].Value}"));
                else if (line.StartsWith("-> Sort:", StringComparison.Ordinal)) warnings.Add(Sorted($"by {line["-> Sort:".Length..].Trim()}"));
            }
        }
        return [.. warnings.Distinct()];
    }
}
