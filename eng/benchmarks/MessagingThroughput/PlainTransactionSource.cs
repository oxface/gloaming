using System.Data.Common;
using System.Diagnostics;
using Gloaming.Messaging;
using IsolationLevel = System.Data.IsolationLevel;

namespace MessagingThroughput;

internal sealed class PlainTransactionSource(Db db, StepState state, InboxTimes times)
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
        if (state.Handled is not { } id)
            return;

        times.Completed.Enqueue((id, Stopwatch.GetTimestamp()));
        if (!times.Committed.TryAdd(id, 0))
            Interlocked.Increment(ref times.CommittedTwice);
        Interlocked.Increment(ref times.Processed);
    }

    private bool _disposed;

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;

        _disposed = true;
        if (_transaction is not null)
            await _transaction.DisposeAsync();
        if (_connection is not null)
            await _connection.DisposeAsync();
    }
}
