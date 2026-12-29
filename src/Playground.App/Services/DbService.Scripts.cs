using System.Data;
using System.Data.Common;
using System.Numerics;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using MySqlConnector;
using Npgsql;
using NpgsqlTypes;

namespace Playground.App.Services;

/// <summary>What keeps a console script on a database server from running past a failure or a stop.</summary>
public sealed partial class DbService
{
    // ───────────────────────────── SQL Server: stop at the first error ─────────────────────────────

    // SQL Server goes on with a batch after most errors, so the script is run as a batch of its own inside a "try".
    // It stays the first statement of its batch, which "create view" and a procedure called without "exec" need.
    // A script that leaves a transaction open is error 266 here, after all of it has run: it says nothing, and is
    // rolled back as it was before. Not when the script itself can run a batch, whose 266 stops it half way.
    const string StopAtFirstError = """
        begin try
            exec sp_executesql @playground_script;
            -- With implicit transactions, the one left open is not an error yet.
            if @@trancount > 0 rollback;
        end try
        begin catch
            if @@trancount > 0 rollback;
            if @playground_keep_quiet = 1 and error_number() = 266 and error_procedure() is null return;
            throw;
        end catch
        """;

    static void RunUntilFirstError(SqlCommand cmd, string script)
    {
        cmd.CommandText = StopAtFirstError;
        cmd.Parameters.Add("@playground_script", SqlDbType.NVarChar, -1).Value = script;
        cmd.Parameters.Add("@playground_keep_quiet", SqlDbType.Bit).Value = !script.Contains("exec", StringComparison.OrdinalIgnoreCase);
    }

    // ───────────────────────────── PostgreSQL: copy to the client ─────────────────────────────

    const string NoCopyOut = "COPY to STDOUT is not supported in the SQL console, so nothing in the script ran.";

    [GeneratedRegex("""--[^\n]*|/\*[\s\S]*?\*/|(?<![\w$])[eE]'(?:\\[\s\S]|''|[^'\\])*'|'(?:''|[^'])*'|"(?:""|[^"])*"|(?<![\w$])\$([A-Za-z_]\w*)?\$[\s\S]*?\$\1\$""")]
    private static partial Regex CommentsAndQuotes();

    [GeneratedRegex(@"(?:^|;)\s*copy\b[^;]*\bto\s+std(?:out|in)\b", RegexOptions.IgnoreCase)]
    private static partial Regex CopyToClient();

    // Npgsql gives up on it only once the server has the whole script, and the server goes on.
    static bool CopiesToClient(string sql) => CopyToClient().IsMatch(CommentsAndQuotes().Replace(sql, " "));

    // ───────────────────────────── stop ─────────────────────────────

    /// <summary>
    /// Once <paramref name="stop"/> fires, stops the server, again and again until the run is <paramref name="done"/>:
    /// a cancel sent before the server has the statement, or while nothing waits on the token, can be lost.
    /// MySQL answers an interrupted "sleep" without an error and goes on, so there the whole connection is killed.
    /// </summary>
    static async Task HaltWhenCancelled(DbConnection conn, DbCommand cmd, string cs, CancellationToken stop, CancellationToken done)
    {
        if (conn is not (NpgsqlConnection or MySqlConnection or SqlConnection)) return;
        using (var either = CancellationTokenSource.CreateLinkedTokenSource(stop, done))
            await Task.Delay(Timeout.Infinite, either.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await Task.Yield();
        for (var wait = 10; !done.IsCancellationRequested; wait = Math.Min(wait * 2, 500))
        {
            try
            {
                if (conn is MySqlConnection mysql) await Kill(cs, mysql.ServerThread, done);
                else cmd.Cancel();
            }
            catch (Exception ex)
            {
                if (!done.IsCancellationRequested) Console.Error.WriteLine($"Stopping a query failed: {ex.Message}");
            }
            await Task.Delay(wait, done).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    static async Task Kill(string cs, int thread, CancellationToken ct)
    {
        await using var conn = new MySqlConnection(cs);
        await conn.OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"kill {thread}";
        await cmd.ExecuteNonQueryAsync(ct);
    }

    // ───────────────────────────── values ─────────────────────────────

    /// <summary>
    /// A server has run the whole script before its values are read, so one that cannot be read must not look like a
    /// failure that stopped it: what comes after has run. It is shown as well as it can be instead.
    /// </summary>
    static object? Value(DbDataReader reader, int i)
    {
        if (reader.IsDBNull(i)) return null;
        try { return reader.GetValue(i); }
        catch (Exception) when (reader is NpgsqlDataReader or MySqlDataReader or SqlDataReader) { return Unreadable(reader, i); }
    }

    static object Unreadable(DbDataReader reader, int i)
    {
        try
        {
            switch (reader)
            {
                case NpgsqlDataReader pg when pg.GetDataTypeName(i) == "interval":
                    var v = pg.GetFieldValue<NpgsqlInterval>(i);
                    return $"{v.Months} mons {v.Days} days {new TimeSpan(v.Time * TimeSpan.TicksPerMicrosecond)}";
                case NpgsqlDataReader pg:
                    return pg.GetFieldValue<BigInteger>(i).ToString();
                case MySqlDataReader mysql:
                    return mysql.GetMySqlDecimal(i).ToString();
                case SqlDataReader sql:
                    // A CLR type (hierarchyid, geometry) has only its bytes; a long decimal has no bytes, only its text.
                    try { return sql.GetSqlBytes(i).Value; }
                    catch (InvalidCastException) { return sql.GetSqlValue(i).ToString()!; }
            }
        }
        catch (Exception) { }
        return $"(unreadable {reader.GetDataTypeName(i)} value)";
    }
}
