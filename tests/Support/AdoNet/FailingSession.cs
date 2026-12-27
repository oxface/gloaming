using System.Data.Common;

namespace Gloaming.Tests.Infrastructure;

// A session whose database fails one chosen statement, without a wait: a proof reaches each statement
// of an operation this way, also those that no other session can make wait. The driver looked at the
// token before that statement, and the caller is cancelled only then.
public abstract class FailingSession(DbConnection connection) : IAsyncDisposable
{
    public DbConnection Connection => connection;

    // Begins a caller's transaction that holds no lock yet.
    public abstract Task<DbTransaction> BeginAsync(CancellationToken cancellationToken);

    // Fails the statement with this number, counted from the next one; zero fails none. Cancels the
    // caller first, if one is given.
    public abstract void FailAt(int statement, CancellationTokenSource? caller);

    // Whether the exception is the driver's for that failed statement.
    public abstract bool Caused(Exception? failure);

    public virtual async ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);
        await connection.DisposeAsync();
    }
}
