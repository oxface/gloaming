using System.Data.Common;
using System.Diagnostics;
using Gloaming.Messaging;
using IsolationLevel = System.Data.IsolationLevel;

namespace MessagingThroughput;

internal sealed class PlainTransactionSource(Db db, InboxTimes times)
    : IInboxTransactionSource<Store>,
        IInboxTransaction
{
    private DbConnection? _connection;
    private DbTransaction? _transaction;
    public DbTransaction Transaction => _transaction!;

    public async Task<IInboxTransaction> BeginAsync(CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref times.Attempts);
        _connection = db.Create();
        await _connection.OpenAsync(cancellationToken);
        _transaction = await _connection.BeginTransactionAsync(
            IsolationLevel.ReadCommitted,
            cancellationToken
        );
        return this;
    }

    public async Task CommitAsync()
    {
        await _transaction!.CommitAsync(CancellationToken.None);
        if (!times.Handled.TryRemove(_transaction, out var handled))
            return;

        long at = Stopwatch.GetTimestamp();
        foreach (var id in handled)
        {
            times.Completed.Enqueue((id, at));
            if (!times.Committed.TryAdd(id, 0))
                Interlocked.Increment(ref times.CommittedTwice);
        }

        Interlocked.Add(ref times.Processed, handled.Count);
    }

    private bool _disposed;

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;

        _disposed = true;
        if (_transaction is not null)
        {
            times.Handled.TryRemove(_transaction, out _);
            await _transaction.DisposeAsync();
        }

        if (_connection is not null)
            await _connection.DisposeAsync();
    }
}
