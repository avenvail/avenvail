using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Avenvail.Api.Data;

/// <summary>
/// Feeds <see cref="PerformanceMetrics"/>: how long each transaction waited to start and to commit, how many commands ran,
/// and how long writes outside a transaction took, which includes waiting for SQLite's write lock. Does nothing unless
/// something listens to the meter.
/// </summary>
public sealed class PerformanceInterceptor : IDbTransactionInterceptor, IDbCommandInterceptor
{
    public void TransactionStarted(DbConnection connection, TransactionEndEventData eventData, DbTransaction result) => Started(eventData.Duration);

    public ValueTask<DbTransaction> TransactionStartedAsync(DbConnection connection, TransactionEndEventData eventData, DbTransaction result, CancellationToken ct = default)
    {
        Started(eventData.Duration);
        return ValueTask.FromResult(result);
    }

    public void TransactionCommitted(DbTransaction transaction, TransactionEndEventData eventData) => Committed(eventData.Duration);

    public Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken ct = default)
    {
        Committed(eventData.Duration);
        return Task.CompletedTask;
    }

    public DbDataReader ReaderExecuted(DbCommand command, CommandExecutedEventData eventData, DbDataReader result)
    {
        Executed(command, eventData.Duration);
        return result;
    }

    public ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken ct = default)
    {
        Executed(command, eventData.Duration);
        return ValueTask.FromResult(result);
    }

    public int NonQueryExecuted(DbCommand command, CommandExecutedEventData eventData, int result)
    {
        Executed(command, eventData.Duration);
        return result;
    }

    public ValueTask<int> NonQueryExecutedAsync(DbCommand command, CommandExecutedEventData eventData, int result, CancellationToken ct = default)
    {
        Executed(command, eventData.Duration);
        return ValueTask.FromResult(result);
    }

    public object? ScalarExecuted(DbCommand command, CommandExecutedEventData eventData, object? result)
    {
        Executed(command, eventData.Duration);
        return result;
    }

    public ValueTask<object?> ScalarExecutedAsync(DbCommand command, CommandExecutedEventData eventData, object? result, CancellationToken ct = default)
    {
        Executed(command, eventData.Duration);
        return ValueTask.FromResult(result);
    }

    private static void Started(TimeSpan duration)
    {
        var tag = PerformanceMetrics.OperationTag;
        PerformanceMetrics.Transactions.Add(1, tag);
        PerformanceMetrics.TransactionBegin.Record(duration.TotalMilliseconds, tag);
        PerformanceMetrics.AddLockWait(duration);
    }

    private static void Committed(TimeSpan duration) =>
        PerformanceMetrics.TransactionCommit.Record(duration.TotalMilliseconds, PerformanceMetrics.OperationTag);

    private static void Executed(DbCommand command, TimeSpan duration)
    {
        var tag = PerformanceMetrics.OperationTag;
        PerformanceMetrics.Commands.Add(1, tag);
        if (command.Transaction is null && IsWrite(command.CommandText))
        {
            PerformanceMetrics.AutocommitWrite.Record(duration.TotalMilliseconds, tag);
            PerformanceMetrics.AddLockWait(duration);
        }
    }

    internal static bool IsWrite(string sql)
    {
        var text = sql.AsSpan().TrimStart();
        return text.StartsWith("INSERT", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("UPDATE", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("DELETE", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("REPLACE", StringComparison.OrdinalIgnoreCase);
    }
}
