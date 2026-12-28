using System.Data.Common;
using Gloaming.Messaging;

namespace MessagingThroughput;

// The connection source of an application without EF Core: one pooled connection for each attempt.
internal sealed class PlainConnectionSource(Db db, Attempts attempts)
    : IOutboxConnectionSource<Store>,
        IAsyncDisposable
{
    private DbConnection? _connection;

    public async Task<DbConnection> OpenAsync(CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref attempts.Value);
        _connection = db.Create();
        await _connection.OpenAsync(cancellationToken);
        return _connection;
    }

    public ValueTask DisposeAsync() => _connection?.DisposeAsync() ?? ValueTask.CompletedTask;
}
