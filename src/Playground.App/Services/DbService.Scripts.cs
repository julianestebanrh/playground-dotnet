using System.Collections;
using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using MySqlConnector;
using Npgsql;
using NpgsqlTypes;
using Playground.App.Core;

namespace Playground.App.Services;

/// <summary>What keeps a console script on a database server from running past a failure or a stop.</summary>
public sealed partial class DbService
{
    // ───────────────────────────── SQL Server: stop at the first error ─────────────────────────────

    // SQL Server goes on with a batch after most errors, so the script is run as a batch of its own inside a "try".
    // It stays the first statement of its batch, which "create view" and a procedure called without "exec" need.
    // A script that leaves a transaction open is error 266 here, after all of it has run: it says nothing, and is
    // rolled back as it was before. A batch the script runs can raise the same 266 and stop it half way, so it is
    // only kept quiet for a script that cannot run one.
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
        cmd.Parameters.Add("@playground_keep_quiet", SqlDbType.Bit).Value = RunsNoOtherBatch(script);
    }

    // A procedure is called with "exec", or without it as the first statement of the script and nowhere else.
    static bool RunsNoOtherBatch(string script)
    {
        var code = WithoutComments("sqlserver", script, codeOnly: true);
        return StartsWithAStatement().IsMatch(code) && !Execute().IsMatch(Number().Replace(code, " "));
    }

    // A keyword, which "save#1" is not, a "(" or a label.
    [GeneratedRegex(@"^[\s;]*(?:\(|\w+:(?!:)|(?:alter|backup|begin|checkpoint|commit|create|dbcc|declare|delete|deny|drop|exec(?:ute)?(?=\s+as\b)|grant|if|insert|merge|print|raiserror|revert|revoke|rollback|save|select|set|truncate|update|use|waitfor|while|with)(?![\w#$@]))", RegexOptions.IgnoreCase)]
    private static partial Regex StartsWithAStatement();

    // Not "execute as", which changes the user, nor the permission "execute", which "@deny" does not grant, nor the end
    // of a name ("last_exec", "a$exec").
    [GeneratedRegex(@"(?<!(?<![\w@#$])(?:grant|revoke|deny)\s+)(?<![\w@#])(?<![\w@#]\$)exec(?:ute)?(?![\w#$@])(?!\s+as(?![\w#$@]))", RegexOptions.IgnoreCase)]
    private static partial Regex Execute();

    // "$1exec" and "1e1exec" are a number and "exec": the number is taken out first. The digits of a name stay. Money
    // has no exponent, so the "e" after it is not part of it.
    [GeneratedRegex(@"(?:(?:[\p{Sc}-[$]]|(?<![\w@#]\$?)\$)\s*[+-]?\s*(?:\d+(?:\.\d*)?|\.\d+)|(?<![\w@#])(?<![\w@#]\$)(?:\d+(?:\.\d*)?|\.\d+)(?:e[+-]?\d*)?)", RegexOptions.IgnoreCase)]
    private static partial Regex Number();

    // ───────────────────────────── PostgreSQL: copy to the client ─────────────────────────────

    const string NoCopyOut = "COPY to STDOUT is not supported in the SQL console, so nothing in the script ran.";

    [GeneratedRegex(@"(?:^|;)\s*copy\b[^;]*\bto\s+std(?:out|in)\b", RegexOptions.IgnoreCase)]
    private static partial Regex CopyToClient();

    // Npgsql gives up on it only once the server has the whole script, and the server goes on.
    static bool CopiesToClient(string sql) => CopyToClient().IsMatch(WithoutComments("postgres", sql, codeOnly: true));

    // ───────────────────────────── PostgreSQL: a script that catches the cancel ─────────────────────────────

    // "when others" lets a cancel through: a handler has to name it, its class or a code of them. Such a script goes on
    // past a cancel, not past the end of its session. A function the server already has is not read.
    [GeneratedRegex(@"\b(?:query_canceled|operator_intervention)\b|['$]57(?:014|000)['$]", RegexOptions.IgnoreCase)]
    private static partial Regex CatchesCancel();

    /// <summary>
    /// The connection to end the session from, opened before the script runs so that the stop does not wait for it.
    /// Null for any other script, and when it cannot be opened: then the script is stopped as any other.
    /// </summary>
    static async Task<DbConnection?> ReadyToEnd(DbConnection conn, string cs, ServerSession session, string sql, CancellationToken ct)
    {
        if (conn is not NpgsqlConnection || session.Server is null || !CatchesCancel().IsMatch(sql)) return null;
        var other = Ending(conn, cs, 5)!;
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(5));
            await other.OpenAsync(limit.Token);
            return other;
        }
        catch (Exception ex)
        {
            await other.DisposeAsync();
            ct.ThrowIfCancellationRequested();
            Console.Error.WriteLine($"Opening the connection to stop a query failed: {ex.Message}");
            return null;
        }
    }

    // ───────────────────────────── connection options ─────────────────────────────

    /// <summary>The saved connection string, without what would keep a script of the console from being stopped.</summary>
    static string ForConsole(string provider, string cs)
    {
        if (provider == "mysql") return ForMySqlRun(cs);
        if (provider != "postgres") return cs;
        // Multiplexed, a connection has no session of its own: there would be nothing to end.
        var options = new NpgsqlConnectionStringBuilder(cs);
        if (!options.Multiplexing) return cs;
        options.Multiplexing = false;
        return options.ConnectionString;
    }

    // ───────────────────────────── MySQL ─────────────────────────────

    // The driver sends a file a script names only under a verified certificate, and otherwise gives up on it once the
    // server has the whole script, which goes on. Told that the client takes no files, the server stops there itself.
    // A command that runs past the driver's time limit closes its connection instead of sending a "kill".
    static string ForMySqlRun(string cs)
    {
        var options = new MySqlConnectionStringBuilder(cs) { CancellationTimeout = -1 };
        if (options.SslMode is not (MySqlSslMode.VerifyCA or MySqlSslMode.VerifyFull)) options.AllowLoadLocalInfile = false;
        return options.ConnectionString;
    }

    // ───────────────────────────── Explain, Benchmark, the schema and the test ─────────────────────────────

    const string MayStillRun = "Its session could not be safely ended, so the query may still be running on the server.";
    const string Unended = TooSlow + " " + MayStillRun;

    /// <summary>
    /// Opens a connection for Explain, Benchmark, the schema or the connection test and runs their statements on it. <paramref name="work"/> is given
    /// the token its driver may watch: none for MySQL, whose cancel is a "kill" sent without knowing which server gets
    /// it. A MySQL run that is stopped, or whose statement ran past the driver's time limit, has its session ended as
    /// the console's is; when that cannot be done, it is answered without, with <see cref="Unended"/>.
    /// </summary>
    static async Task<T> OnConnection<T>(string provider, string cs, TimeSpan limit,
        Func<DbConnection, CancellationToken, Task<T>> work, CancellationToken stop)
    {
        if (provider == "sqlserver") return await OnSqlServer(cs, limit, work, stop);
        if (provider != "mysql")
        {
            await using var conn = Create(provider, cs);
            await conn.OpenAsync(stop);
            return await work(conn, stop);
        }

        var unanswered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = Run();
        await Task.WhenAny(run, unanswered.Task);
        // An answer given just before the run ended is the one that knows the query may still be running.
        if (unanswered.Task.IsCompleted)
        {
            if (!await unanswered.Task) throw new ApiException(400, Unended);
            stop.ThrowIfCancellationRequested();
            throw new ApiException(400, TooSlow);
        }
        try { return await run; }
        // Past the stop, what the driver says is only how the run was stopped.
        catch (Exception e) when (stop.IsCancellationRequested && e is not (ApiException or OperationCanceledException))
        {
            throw new OperationCanceledException(stop);
        }

        async Task<T> Run()
        {
            var (opened, reach) = await OpenForConsole(provider, ForMySqlRun(cs), stop);
            await using var conn = opened;
            var session = await SessionOf(conn, limit, stop);
            using var halt = CancellationTokenSource.CreateLinkedTokenSource(stop);
            using var done = new CancellationTokenSource();
            var halting = HaltWhenCancelled(conn, null, reach, session, null, halt.Token, done.Token,
                ended => unanswered.TrySetResult(ended));
            try
            {
                stop.ThrowIfCancellationRequested();
                return await work(conn, CancellationToken.None);
            }
            // The driver gave up on the statement, not the server: past its time limit the connection is only closed.
            catch (MySqlException e) when (e.ErrorCode == MySqlErrorCode.CommandTimeoutExpired)
            {
                halt.Cancel();
                throw new ApiException(400, TooSlow);
            }
            finally
            {
                done.Cancel();
                await halting;
            }
        }
    }

    /// <summary>
    /// The same for SQL Server, within <paramref name="limit"/>. Its driver is given the token, which it answers with a
    /// cancel: <see cref="HaltWhenCancelled"/> ends the wait for a server that does not confirm it.
    /// </summary>
    static async Task<T> OnSqlServer<T>(string cs, TimeSpan limit, Func<DbConnection, CancellationToken, Task<T>> work,
        CancellationToken stop)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
        timeout.CancelAfter(limit);
        await using var conn = new SqlConnection(cs);
        using var done = new CancellationTokenSource();
        var halting = HaltWhenCancelled(conn, null, cs, default, null, timeout.Token, done.Token, _ => { });
        try
        {
            await conn.OpenAsync(timeout.Token);
            return await work(conn, timeout.Token);
        }
        // Past the limit, what the driver says is only how it was stopped. -2 is its own time limit.
        catch (Exception e) when (e is SqlException { Number: -2 } || timeout.IsCancellationRequested && e is not ApiException)
        {
            stop.ThrowIfCancellationRequested();
            throw new ApiException(400, TooSlow);
        }
        finally
        {
            done.Cancel();
            await halting;
        }
    }

    // Under a verified certificate the driver does send files. One it cannot read it sends as an empty one and the
    // server goes on with the script, so every file a script names is opened before anything runs. No stored program
    // and no prepared statement can load one, so each is written in the script.
    static void RefuseUnreadableFiles(string cs, string sql)
    {
        if (!new MySqlConnectionStringBuilder(cs).AllowLoadLocalInfile) return;
        // A version comment for a later server is skipped whole, and which server this is is not known yet.
        foreach (var runs in (bool[])[true, false])
            foreach (Match match in LoadLocalFile().Matches(WithoutMySqlComments(sql, runs)))
            {
                if (!match.Groups["file"].Success) continue;
                var name = Unquoted(match.Groups["file"].Value);
                if (!CanRead(name)) throw new ApiException(400, $"The file '{name}' cannot be read, so nothing in the script ran.");
            }
    }

    // With <paramref name="runs"/>, what "/*!" opens is SQL, and only its marks are blanks.
    static string WithoutMySqlComments(string sql, bool runs)
    {
        var code = new StringBuilder(sql.Length);
        var (at, open) = (0, false);
        while (CommentOrString().Match(sql, at) is { Success: true } part)
        {
            // Outside of "/*!", it is a "*" with a comment or a "/" after it.
            if (part.Value == "*/" && !open)
            {
                code.Append(sql, at, part.Index + 1 - at);
                at = part.Index + 1;
                continue;
            }
            code.Append(sql, at, part.Index - at).Append(part.Groups["string"].Success ? part.Value : " ");
            at = part.Index + part.Length;
            if (part.Value == "*/") open = false;
            if (!part.Groups["opens"].Success) continue;
            if (runs) open = true;
            else at = sql.IndexOf("*/", at, StringComparison.Ordinal) is var end and >= 0 ? end + 2 : sql.Length;
        }
        return code.Append(sql, at, sql.Length - at).ToString();
    }

    [GeneratedRegex(@"(?<string>'(?:\\.|[^'\\])*'|""(?:\\.|[^""\\])*""|`[^`]*`)|--(?=[\x00-\x20]|$)[^\n]*|#[^\n]*|(?<opens>/\*M?!\d*)|/\*.*?(?:\*/|$)|\*/", RegexOptions.Singleline)]
    private static partial Regex CommentOrString();

    // A string is matched whole, so that what it says is not taken for a statement.
    [GeneratedRegex(@"'(?:\\.|[^'\\])*'|""(?:\\.|[^""\\])*""|`[^`]*`|\bload\s+(?:data|xml)\s+(?:(?:low_priority|concurrent)\s+)?local\s+infile\s*(?:_\w+\s*)?(?<file>'(?:\\.|''|[^'\\])*'|""(?:\\.|""""|[^""\\])*"")", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex LoadLocalFile();

    // A named pipe holds nothing until it is opened, and whatever opens it here takes what is written to it. So outside
    // Windows, which keeps no pipes among its files, what holds nothing, or is a link, is only asked about. A file with
    // something in it is opened, which also tells of a folder that is kept private.
    static bool CanRead(string name)
    {
        if (name.Contains('\0')) return false;
        try
        {
            // Asked by the full path .NET opens, which the driver does too.
            var file = new FileInfo(name);
            if (!OperatingSystem.IsWindows() && !Directory.Exists(name) && access(file.FullName, ReadAccess) == 0
                && (file.LinkTarget is not null || file.Length == 0)) return true;
            File.OpenRead(name).Dispose();
            return true;
        }
        catch (Exception) { return false; }
    }

    const int ReadAccess = 4;

    [DllImport("libc")]
    static extern int access([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int mode);

    // The name as the server reads it, which is what it asks the client for.
    static string Unquoted(string literal)
    {
        var quote = literal[0].ToString();
        return Regex.Replace(literal[1..^1], $@"\\(.)|{quote}{quote}", escape => escape.Groups[1].Value switch
        {
            "" => quote,
            "0" => "\0",
            "b" => "\b",
            "n" => "\n",
            "r" => "\r",
            "t" => "\t",
            "Z" => "\u001a",
            var other => other,
        }, RegexOptions.Singleline);
    }

    // ───────────────────────────── connect ─────────────────────────────

    /// <summary>
    /// Opens the console's connection, and tells the string that reaches the same server again, to end its session
    /// from. A string may name several: Npgsql says which one it chose, MySqlConnector does not, so a MySQL
    /// connection is opened with one server named at a time.
    /// </summary>
    static async Task<(DbConnection Connection, string Reach)> OpenForConsole(string provider, string cs, CancellationToken ct)
    {
        var each = provider == "mysql" ? OneServerEach(cs) : [cs];
        for (var i = 0; ; i++)
        {
            var conn = Create(provider, each[i]);
            try
            {
                await conn.OpenAsync(ct);
                return (conn, conn is NpgsqlConnection postgres ? OnlyServer(postgres, each[i]) : each[i]);
            }
            catch (Exception)
            {
                await conn.DisposeAsync();
                if (i == each.Count - 1 || ct.IsCancellationRequested) throw;
            }
        }
    }

    // In the order the driver would try them: as listed to fail over, any of them first to balance the load.
    static List<string> OneServerEach(string cs)
    {
        var options = new MySqlConnectionStringBuilder(cs);
        var servers = options.Server.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (!options.Server.Contains(',') || servers.Length == 0) return [cs];
        if (options.LoadBalance != MySqlLoadBalance.FailOver) Random.Shared.Shuffle(servers);
        return servers.Select(server => new MySqlConnectionStringBuilder(cs) { Server = server }.ConnectionString).ToList();
    }

    static string OnlyServer(NpgsqlConnection conn, string cs)
    {
        var options = new NpgsqlConnectionStringBuilder(cs);
        if (options.Host?.Contains(',') != true) return cs;
        options.Host = conn.Host;
        options.Port = conn.Port;
        // Both are only for a choice between servers.
        options.LoadBalanceHosts = false;
        options.TargetSessionAttributes = null;
        return options.ConnectionString;
    }

    // ───────────────────────────── stop ─────────────────────────────

    /// <summary>
    /// Once <paramref name="stop"/> fires, stops the server, again and again until the run is <paramref name="done"/>.
    /// A cancel is lost when it is sent before the server has the statement, between two statements or while nothing
    /// waits on the token, and MySQL answers an interrupted "sleep" without an error and goes on. So MySQL and
    /// PostgreSQL have the whole session ended, from a connection of its own, and SQL Server is cancelled repeatedly.
    /// MySQL is never cancelled, and a SQL Server may not confirm a cancel: a run that does not return is answered
    /// without it, by <paramref name="answer"/>, which is told whether the session was ended.
    /// </summary>
    static async Task HaltWhenCancelled(DbConnection conn, DbCommand? cmd, string cs, ServerSession session, DbConnection? ready,
        CancellationToken stop, CancellationToken done, Action<bool> answer)
    {
        if (conn is not (NpgsqlConnection or MySqlConnection or SqlConnection)) return;
        using (var either = CancellationTokenSource.CreateLinkedTokenSource(stop, done))
            await Task.Delay(Timeout.Infinite, either.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        // Even if the run is over by now: a driver can give up on an answer while the server goes on.
        if (!stop.IsCancellationRequested) return;
        await Task.Yield();
        // The session is not to be lent to the next run, and a transaction it left open not to keep its locks.
        if (conn is NpgsqlConnection postgres) NpgsqlConnection.ClearPool(postgres);
        else if (conn is MySqlConnection mysql) await MySqlConnection.ClearPoolAsync(mysql);
        else SqlConnection.ClearPool((SqlConnection)conn);
        if (conn is MySqlConnection)
        {
            var ending = EndSession(conn, cs, session);
            await Task.WhenAny(ending, Task.Delay(TimeSpan.FromSeconds(5)));
            var ended = ending is { IsCompleted: true, Result: true };
            // A connection that stopped answering would keep the answer waiting for a session that is gone.
            if (ended) await Task.Delay(TimeSpan.FromSeconds(5), done).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            // A run that lost its connection is over here, not on the server.
            if (!done.IsCancellationRequested || (!ended && conn.State != ConnectionState.Open)) answer(ended);
            if (session.Server is not null && !await ending) _ = EndLater(conn, cs, session);
            return;
        }
        // The connection opened ahead goes first, for as long as a busy server may take to end the session: a script that
        // catches the cancel swallows one sent before that. Silent, it must not keep the cancel waiting for long.
        var ahead = Task.FromResult(false);
        if (ready is not null)
        {
            ahead = EndSession(conn, cs, session, ready: ready);
            await Task.WhenAny(ahead, Task.Delay(TimeSpan.FromSeconds(2)));
            if (ahead is { IsCompleted: true, Result: true }) return;
            Cancel();
        }
        var silent = conn is SqlConnection sql ? CloseIfUnconfirmed(sql, done, answer) : Task.CompletedTask;
        try
        {
            for (var wait = 10; ; wait = Math.Min(wait * 2, 500))
            {
                if (await EndSession(conn, cs, session)) return;
                Cancel();
                if (done.IsCancellationRequested) break;
                await Task.Delay(wait, done).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
            // The driver has given up on the run, which the server can still be going on with.
            if (session.Server is not null && !await ahead) _ = EndLater(conn, cs, session);
        }
        // Its connection is disposed of once this returns.
        finally { await Task.WhenAll(ahead, silent); }

        void Cancel()
        {
            try { cmd?.Cancel(); }
            catch (Exception ex) { Console.Error.WriteLine($"Stopping a query failed: {ex.Message}"); }
        }
    }

    // SqlClient waits for a server to confirm a cancel with no time limit of its own, not even the command's: closing
    // the connection is what ends the wait. It is the console's own connection, and nothing else is asked to end.
    static async Task CloseIfUnconfirmed(SqlConnection conn, CancellationToken done, Action<bool> answer)
    {
        await Task.Delay(TimeSpan.FromSeconds(5), done).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (done.IsCancellationRequested) return;
        answer(false);
        try { conn.Close(); }
        catch (Exception ex) { Console.Error.WriteLine($"Closing a connection that stopped answering failed: {ex.Message}"); }
    }

    // A server too slow to end a session in the time given is given longer, without keeping the answer back.
    static async Task EndLater(DbConnection conn, string cs, ServerSession session)
    {
        foreach (var seconds in (int[])[10, 20, 30])
        {
            await Task.Delay(TimeSpan.FromSeconds(1));
            if (await EndSession(conn, cs, session, seconds)) return;
        }
    }

    /// <summary>
    /// The number the server knows a connection by, and what tells that server from others. Without the second, the
    /// number is not proven to be this connection's there, and no session is ended by it.
    /// </summary>
    internal readonly record struct ServerSession(long Number, string? Server);

    // What the user is told when a script is left as it is.
    const string StillRunning = "The console could not safely end its session, so the script may still be running on the server.";

    // The same for every session of one server, and for no other server.
    const string PostgresServer = "extract(epoch from pg_postmaster_start_time())::text";
    // MariaDB, which has no "server_uuid", skips what is inside "/*!50700"; MySQL 5.7 and later read it.
    const string MySqlServer = "concat_ws(':', @@hostname, @@port, @@server_id /*!50700 , @@server_uuid */)";

    /// <summary>
    /// Asked over the connection itself, before its script. A proxy or a pooler can give a client a number of its own,
    /// which on the server is another session's or nobody's: PostgreSQL then answers nothing, and MySQL is asked for
    /// the number it goes by instead of the one in the greeting.
    /// </summary>
    internal static async Task<ServerSession> SessionOf(DbConnection conn, TimeSpan limit, CancellationToken ct)
    {
        if (conn is not (NpgsqlConnection or MySqlConnection)) return default;
        await using var cmd = conn.CreateCommand();
        try
        {
            if (conn is NpgsqlConnection postgres)
            {
                cmd.CommandText = $"select {PostgresServer} where pg_backend_pid() = {postgres.ProcessID}";
                cmd.CommandTimeout = (int)limit.TotalSeconds + 30;
                return new(postgres.ProcessID, await cmd.ExecuteScalarAsync(ct) as string);
            }
            // No token here either (see the script's): past its time limit the driver closes the connection.
            cmd.CommandTimeout = (int)Math.Ceiling(limit.TotalSeconds);
            // In these words, or ProxySQL answers with a number that is not the one its "kill" goes by.
            cmd.CommandText = "select connection_id()";
            var number = Convert.ToInt64(await cmd.ExecuteScalarAsync());
            ct.ThrowIfCancellationRequested();
            cmd.CommandText = $"select {MySqlServer}";
            return new(number, await cmd.ExecuteScalarAsync() as string);
        }
        // A server that cannot answer it proves nothing, and the script still runs. A connection it broke says why.
        catch (DbException) when (!ct.IsCancellationRequested && conn.State == ConnectionState.Open) { return default; }
    }

    /// <summary>False when the session could not be ended: PostgreSQL has a cancel left, MySQL nothing.</summary>
    internal static async Task<bool> EndSession(DbConnection conn, string cs, ServerSession session, int seconds = 5, DbConnection? ready = null)
    {
        if (session.Server is null) return false;
        if (conn is MySqlConnection) return await EndMySqlSession(conn, cs, session, seconds);
        await using var opened = ready is null ? Ending(conn, cs, seconds) : null;
        var other = ready ?? opened;
        if (other is null) return false;
        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
            if (other.State != ConnectionState.Open) await other.OpenAsync(limit.Token);
            await using var cmd = other.CreateCommand();
            // "set role none": a login given another role by default may only end its own sessions as itself. For the
            // transaction alone, as a pooler lends the server connection on. Another server has another start time.
            await using var transaction = await other.BeginTransactionAsync(limit.Token);
            cmd.Transaction = transaction;
            cmd.CommandText = $"set local role none; select pg_terminate_backend(pid) from pg_stat_activity where pid = {session.Number} and usename = session_user and {PostgresServer} = @server";
            ((NpgsqlCommand)cmd).Parameters.AddWithValue("server", session.Server);
            var ended = await cmd.ExecuteScalarAsync(limit.Token) is true;
            await transaction.CommitAsync(limit.Token);
            return ended;
        }
        // Whatever went wrong, running out of time included, a cancel is what is left.
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Ending a query's session failed: {ex.Message}");
            return false;
        }
    }

    // Behind a balancer a new connection can reach another server, where the number is someone else's: it is tried
    // again until it reaches the server of the session. Its commands take no token, so that none of them has the driver
    // send a "kill" of its own.
    static async Task<bool> EndMySqlSession(DbConnection conn, string cs, ServerSession session, int seconds)
    {
        // Kept open until the end: a balancer that picks the least busy server would give the same one again.
        var elsewhere = new List<DbConnection>();
        var clock = Stopwatch.StartNew();
        var failure = "no new connection reached its server";
        var pause = 100;
        try
        {
            while (elsewhere.Count < 20 && clock.Elapsed.TotalSeconds < seconds)
            {
                var other = Ending(conn, cs, seconds)!;
                try
                {
                    await other.OpenAsync();
                    await using var cmd = other.CreateCommand();
                    cmd.CommandText = $"select {MySqlServer}";
                    if (await cmd.ExecuteScalarAsync() as string != session.Server)
                    {
                        elsewhere.Add(other);
                        continue;
                    }
                    cmd.CommandText = $"kill {session.Number}";
                    await cmd.ExecuteNonQueryAsync();
                    await other.DisposeAsync();
                    return true;
                }
                // It ended by itself in the meantime.
                catch (MySqlException ex) when (ex.ErrorCode == MySqlErrorCode.NoSuchThread)
                {
                    await other.DisposeAsync();
                    return true;
                }
                catch (Exception ex)
                {
                    await other.DisposeAsync();
                    failure = ex.Message;
                    // A server with no room for a connection is not to be flooded with them.
                    await Task.Delay(pause);
                    pause = Math.Min(pause * 2, 1000);
                }
            }
            Console.Error.WriteLine($"Ending a query's session failed: {failure}");
            return false;
        }
        finally
        {
            foreach (var other in elsewhere) await other.DisposeAsync();
        }
    }

    // Not from the pool, which may have no room for another. The driver's own time limits are set too: waiting for
    // a server to answer a new connection, Npgsql does not heed the token.
    static DbConnection? Ending(DbConnection conn, string cs, int seconds) => conn switch
    {
        NpgsqlConnection => new NpgsqlConnection(new NpgsqlConnectionStringBuilder(cs)
            { Pooling = false, Timeout = seconds, CommandTimeout = seconds }.ConnectionString),
        MySqlConnection => new MySqlConnection(new MySqlConnectionStringBuilder(cs)
            { Pooling = false, ConnectionTimeout = (uint)seconds, DefaultCommandTimeout = (uint)seconds, CancellationTimeout = -1 }
            .ConnectionString),
        _ => null,
    };

    // ───────────────────────────── values ─────────────────────────────

    // Npgsql loads a database's types once for a connection string, so the value of one made later cannot be read.
    // They are loaded again before the run that follows a script that makes one, or a value that could not be read.
    readonly ConcurrentDictionary<string, bool> staleTypes = new();

    async Task ReloadTypes(DbConnection conn, string cs, string sql, CancellationToken ct)
    {
        if (conn is not NpgsqlConnection postgres) return;
        // Forgotten first: a server that will not answer this must not fail every run after it.
        if (staleTypes.TryRemove(cs, out _)) await postgres.ReloadTypesAsync(ct);
        if (Regex.IsMatch(sql, @"\bcreate\s+(type|domain|extension)\b", RegexOptions.IgnoreCase)) staleTypes[cs] = true;
    }

    /// <summary>
    /// A server has run the whole script before its values are read, so one that cannot be read must not look like a
    /// failure that stopped it: what comes after has run. It is shown as well as it can be instead.
    /// </summary>
    static object? Value(DbDataReader reader, int i, ref bool unreadable)
    {
        if (reader.IsDBNull(i)) return null;
        try { return reader is NpgsqlDataReader postgres ? PostgresValue(postgres, i) : reader.GetValue(i); }
        catch (Exception) when (reader is NpgsqlDataReader or MySqlDataReader or SqlDataReader)
        {
            unreadable = true;
            return Unreadable(reader, i);
        }
    }

    // Npgsql reads an interval as a TimeSpan, which drops negative months and wraps around when it is too long.
    static object PostgresValue(NpgsqlDataReader reader, int i)
    {
        var type = reader.GetPostgresType(i).DisplayName;
        if (type == "interval") return Interval(reader.GetFieldValue<NpgsqlInterval>(i));
        if (type == "interval[]")
            return reader.GetFieldValue<NpgsqlInterval?[]>(i).Select(v => v is { } one ? Interval(one) : null).ToArray();
        object value;
        try { value = reader.GetValue(i); }
        catch (Exception)
        {
            if (WithNulls(reader, i, type) is { } array) return array;
            throw;
        }
        // Inside a record or another array, an interval is already the TimeSpan that may be another value.
        return value is Array parts && HoldsTimeSpan(parts) ? throw new InvalidCastException() : value;
    }

    static bool HoldsTimeSpan(Array array)
    {
        // Values say by their type what they are: a long "bytea" is not walked, nor a long array of numbers.
        var type = array.GetType().GetElementType()!;
        if (type.IsValueType) return array.Length > 0 && (Nullable.GetUnderlyingType(type) ?? type) == typeof(TimeSpan);
        return array.Cast<object?>().Any(part => part is TimeSpan || part is Array inner && HoldsTimeSpan(inner));
    }

    // An array with a NULL among its values is only read as one of nullable values, asked for by name.
    // "ArrayNullabilityMode" would do it for all of them, but then Npgsql 10 reads no array of timestamps.
    static object? WithNulls(NpgsqlDataReader reader, int i, string type) => type switch
    {
        "boolean[]" => reader.GetFieldValue<bool?[]>(i),
        "smallint[]" => reader.GetFieldValue<short?[]>(i),
        "integer[]" => reader.GetFieldValue<int?[]>(i),
        "bigint[]" => reader.GetFieldValue<long?[]>(i),
        "real[]" => reader.GetFieldValue<float?[]>(i),
        "double precision[]" => reader.GetFieldValue<double?[]>(i),
        "numeric[]" => reader.GetFieldValue<decimal?[]>(i),
        "uuid[]" => reader.GetFieldValue<Guid?[]>(i),
        "date[]" => reader.GetFieldValue<DateOnly?[]>(i),
        "time without time zone[]" => reader.GetFieldValue<TimeOnly?[]>(i),
        "timestamp without time zone[]" or "timestamp with time zone[]" => reader.GetFieldValue<DateTime?[]>(i),
        _ => null,
    };

    // Out of range (infinity, or more hours than a TimeSpan holds) it throws rather than wrap into another value.
    static object Interval(NpgsqlInterval v)
    {
        var time = checked(v.Time * TimeSpan.TicksPerMicrosecond);
        var total = (Int128)v.Days * TimeSpan.TicksPerDay + time;
        if (v.Months == 0 && total >= long.MinValue && total <= long.MaxValue) return new TimeSpan((long)total);
        return $"{v.Months} mons {v.Days} days {new TimeSpan(time)}";
    }

    static object Unreadable(DbDataReader reader, int i)
    {
        try
        {
            switch (reader)
            {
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

    // What is shown of a long value.
    static string Cut(string s) => s.Length > 4000 ? s[..4000] + "…" : s;

    // One more than is shown, so that it is seen to be cut.
    static string Bits(BitArray bits) => string.Concat(bits.Cast<bool>().Take(4001).Select(bit => bit ? '1' : '0'));

    // As PostgreSQL writes an array. It stops once it is longer than what is shown.
    static string ArrayText(Array array)
    {
        var text = new StringBuilder();
        var at = new int[array.Rank];
        Add(0);
        return text.ToString();

        void Add(int dimension)
        {
            text.Append('{');
            var first = array.GetLowerBound(dimension);
            for (var i = first; i <= array.GetUpperBound(dimension) && text.Length <= 4000; i++)
            {
                if (i > first) text.Append(',');
                at[dimension] = i;
                if (dimension < array.Rank - 1) Add(dimension + 1);
                else text.Append(Element(array.GetValue(at)));
            }
            text.Append('}');
        }

        static string Element(object? value)
        {
            if (value is null) return "NULL";
            if (value is bool b) return b ? "t" : "f";
            var shown = Convert.ToString(Cell(value), System.Globalization.CultureInfo.InvariantCulture) ?? "";
            var plain = shown.Length > 0 && !shown.Equals("NULL", StringComparison.OrdinalIgnoreCase)
                && !shown.Any(c => c is '{' or '}' or ',' or '"' or '\\' || char.IsWhiteSpace(c));
            // An array inside another keeps its braces.
            if (plain || value is Array and not byte[]) return shown;
            return Quoted(shown);
        }
    }

    // As PostgreSQL writes an "hstore", which stops once it is longer than what is shown too.
    static string HstoreText(Dictionary<string, string?> pairs)
    {
        var text = new StringBuilder();
        foreach (var (key, value) in pairs)
        {
            if (text.Length > 4000) break;
            if (text.Length > 0) text.Append(", ");
            text.Append(Quoted(key)).Append("=>").Append(value is null ? "NULL" : Quoted(value));
        }
        return text.ToString();
    }

    static string Quoted(string s) => $"\"{s.Replace("\\", "\\\\").Replace("\"", "\\\"")}\"";
}
