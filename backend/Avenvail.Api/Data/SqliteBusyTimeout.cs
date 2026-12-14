using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Avenvail.Api.Data;

/// <summary>
/// Lets SQLite wait for a busy write lock itself, retrying within a few milliseconds of it coming free. Without a busy
/// timeout, Microsoft.Data.Sqlite sleeps 150 ms between attempts, so every lock clash costs at least that long. The wait is
/// set to each command's own timeout before it runs, and to the connection's default before a transaction starts or
/// commits, so no statement waits longer than its timeout allows.
/// </summary>
public sealed class SqliteBusyTimeout : DbConnectionInterceptor, IDbCommandInterceptor, IDbTransactionInterceptor
{
    public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData) => SetDefault(connection);

    public override Task ConnectionOpenedAsync(DbConnection connection, ConnectionEndEventData eventData, CancellationToken ct = default)
    {
        SetDefault(connection);
        return Task.CompletedTask;
    }

    public InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
    {
        Set(command);
        return result;
    }

    public ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken ct = default)
    {
        Set(command);
        return ValueTask.FromResult(result);
    }

    public InterceptionResult<int> NonQueryExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
    {
        Set(command);
        return result;
    }

    public ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken ct = default)
    {
        Set(command);
        return ValueTask.FromResult(result);
    }

    public InterceptionResult<object> ScalarExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<object> result)
    {
        Set(command);
        return result;
    }

    public ValueTask<InterceptionResult<object>> ScalarExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken ct = default)
    {
        Set(command);
        return ValueTask.FromResult(result);
    }

    public InterceptionResult<DbTransaction> TransactionStarting(DbConnection connection, TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result)
    {
        SetDefault(connection);
        return result;
    }

    public ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(DbConnection connection, TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result, CancellationToken ct = default)
    {
        SetDefault(connection);
        return ValueTask.FromResult(result);
    }

    public InterceptionResult TransactionCommitting(DbTransaction transaction, TransactionEventData eventData, InterceptionResult result)
    {
        SetDefault(transaction.Connection);
        return result;
    }

    public ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction, TransactionEventData eventData, InterceptionResult result, CancellationToken ct = default)
    {
        SetDefault(transaction.Connection);
        return ValueTask.FromResult(result);
    }

    private static void Set(DbCommand command)
    {
        if (command.Connection is SqliteConnection sqlite)
        {
            Apply(sqlite, command.CommandTimeout);
        }
    }

    private static void SetDefault(DbConnection? connection)
    {
        if (connection is SqliteConnection sqlite)
        {
            Apply(sqlite, sqlite.DefaultTimeout);
        }
    }

    /// <summary>Zero seconds means no limit, as it does for the command timeout; SQLite's zero would mean no waiting at all.</summary>
    internal static int Milliseconds(int seconds) => seconds <= 0 ? int.MaxValue : (int)Math.Min(int.MaxValue, seconds * 1000L);

    private static void Apply(SqliteConnection connection, int seconds)
    {
        if (connection.Handle is { } handle)
        {
            SQLitePCL.raw.sqlite3_busy_timeout(handle, Milliseconds(seconds));
        }
    }
}
