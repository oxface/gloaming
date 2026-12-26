using System.Data.Common;

namespace Gloaming.Messaging.StorageBehaviour;

// The caller's transaction, ended the way the caller's data access ends it.
public abstract class StorageTransaction : IAsyncDisposable
{
    public abstract DbTransaction Transaction { get; }

    public abstract Task CommitAsync();

    public abstract Task RollbackAsync();

    public abstract ValueTask DisposeAsync();
}
