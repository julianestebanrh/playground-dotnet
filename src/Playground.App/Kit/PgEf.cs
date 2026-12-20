// Playground .NET Kit — EF Core integration. Added to a project only when it references Microsoft.EntityFrameworkCore.
#nullable enable
#pragma warning disable
using System;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Playground;

/// <summary>Reports every command EF Core sends to the database (text, duration, parameters) to the Queries tab.</summary>
public sealed class PgSqlInterceptor : DbCommandInterceptor
{
    static void Report(DbCommand c, TimeSpan d, string kind, string? error = null)
    {
        var ps = c.Parameters.Cast<DbParameter>().Take(8).Select(p => $"{p.ParameterName}={p.Value}").ToArray();
        Pg.TraceSql(c.CommandText, d.TotalMilliseconds, kind, c.Parameters.Count, ps.Length > 0 ? string.Join(", ", ps) : null, error);
    }

    public override DbDataReader ReaderExecuted(DbCommand command, CommandExecutedEventData e, DbDataReader result)
    { Report(command, e.Duration, "reader"); return result; }

    public override ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command, CommandExecutedEventData e, DbDataReader result, CancellationToken ct = default)
    { Report(command, e.Duration, "reader"); return new(result); }

    public override int NonQueryExecuted(DbCommand command, CommandExecutedEventData e, int result)
    { Report(command, e.Duration, "nonquery"); return result; }

    public override ValueTask<int> NonQueryExecutedAsync(DbCommand command, CommandExecutedEventData e, int result, CancellationToken ct = default)
    { Report(command, e.Duration, "nonquery"); return new(result); }

    public override object? ScalarExecuted(DbCommand command, CommandExecutedEventData e, object? result)
    { Report(command, e.Duration, "scalar"); return result; }

    public override ValueTask<object?> ScalarExecutedAsync(DbCommand command, CommandExecutedEventData e, object? result, CancellationToken ct = default)
    { Report(command, e.Duration, "scalar"); return new(result); }

    public override void CommandFailed(DbCommand command, CommandErrorEventData e)
        => Report(command, e.Duration, "reader", e.Exception.Message);

    public override Task CommandFailedAsync(DbCommand command, CommandErrorEventData e, CancellationToken ct = default)
    { Report(command, e.Duration, "reader", e.Exception.Message); return Task.CompletedTask; }
}

public static class PgEfExtensions
{
    /// <summary>Call inside OnConfiguring: <c>options.UseSqlite(...).UsePgProfiler()</c>.</summary>
    public static DbContextOptionsBuilder UsePgProfiler(this DbContextOptionsBuilder builder) => builder.AddInterceptors(new PgSqlInterceptor());

    public static DbContextOptionsBuilder<T> UsePgProfiler<T>(this DbContextOptionsBuilder<T> builder) where T : DbContext
        => (DbContextOptionsBuilder<T>)((DbContextOptionsBuilder)builder).AddInterceptors(new PgSqlInterceptor());
}
