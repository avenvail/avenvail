using System.Data.Common;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Avenvail.Api.Data;

/// <summary>
/// Feeds <see cref="PerformanceMetrics"/>: how long each transaction waited to start, held the database and took to commit,
/// how many commands ran, and how long writes outside a transaction took (waiting for the lock and writing, together).
/// Returns at once unless something listens to the meter.
/// </summary>
public sealed class PerformanceInterceptor : IDbTransactionInterceptor, IDbCommandInterceptor
{
    private readonly ConditionalWeakTable<DbTransaction, StrongBox<long>> _opened = [];

    public DbTransaction TransactionStarted(DbConnection connection, TransactionEndEventData eventData, DbTransaction result)
    {
        Started(result, eventData.Duration);
        return result;
    }

    public ValueTask<DbTransaction> TransactionStartedAsync(DbConnection connection, TransactionEndEventData eventData, DbTransaction result, CancellationToken ct = default)
    {
        Started(result, eventData.Duration);
        return ValueTask.FromResult(result);
    }

    public void TransactionCommitted(DbTransaction transaction, TransactionEndEventData eventData) => Ended(transaction, eventData.Duration, committed: true);

    public Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken ct = default)
    {
        Ended(transaction, eventData.Duration, committed: true);
        return Task.CompletedTask;
    }

    public void TransactionRolledBack(DbTransaction transaction, TransactionEndEventData eventData) => Ended(transaction, eventData.Duration, committed: false);

    public Task TransactionRolledBackAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken ct = default)
    {
        Ended(transaction, eventData.Duration, committed: false);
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

    private void Started(DbTransaction transaction, TimeSpan duration)
    {
        if (!PerformanceMetrics.Active)
        {
            return;
        }
        var tag = PerformanceMetrics.OperationTag;
        PerformanceMetrics.Transactions.Add(1, tag);
        PerformanceMetrics.TransactionBegin.Record(duration.TotalMilliseconds, tag);
        PerformanceMetrics.Tracked?.AddBeginWait(duration);
        if (PerformanceMetrics.TransactionHeld.Enabled)
        {
            _opened.AddOrUpdate(transaction, new StrongBox<long>(Stopwatch.GetTimestamp()));
        }
    }

    private void Ended(DbTransaction transaction, TimeSpan duration, bool committed)
    {
        if (!PerformanceMetrics.Active)
        {
            return;
        }
        var tag = PerformanceMetrics.OperationTag;
        if (committed)
        {
            PerformanceMetrics.TransactionCommit.Record(duration.TotalMilliseconds, tag);
        }
        if (_opened.TryGetValue(transaction, out var opened))
        {
            _opened.Remove(transaction);
            PerformanceMetrics.TransactionHeld.Record(Stopwatch.GetElapsedTime(opened.Value).TotalMilliseconds, tag);
        }
    }

    private static void Executed(DbCommand command, TimeSpan duration)
    {
        if (!PerformanceMetrics.Active)
        {
            return;
        }
        var tag = PerformanceMetrics.OperationTag;
        PerformanceMetrics.Commands.Add(1, tag);
        if (command.Transaction is null && IsWrite(command.CommandText))
        {
            PerformanceMetrics.AutocommitWrite.Record(duration.TotalMilliseconds, tag);
            PerformanceMetrics.Tracked?.AddAutocommitWrite(duration);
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
