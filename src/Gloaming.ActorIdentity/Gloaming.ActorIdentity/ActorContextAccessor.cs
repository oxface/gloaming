namespace Gloaming.ActorIdentity;

/// <summary>Holds the actor context of one operation scope.</summary>
/// <remarks>The host initializes it once, before business work starts, and disposes it after all
/// the operation's branches finish. Concurrent reads are safe.</remarks>
public sealed class ActorContextAccessor
    : IActorContextAccessor,
        IActorContextInitializer,
        IDisposable
{
    private volatile ActorContext? _context;
    private volatile bool _disposed;

    /// <inheritdoc />
    public ActorContext Current
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            return _context
                ?? throw new InvalidOperationException("Actor context has not been initialized.");
        }
    }

    /// <inheritdoc />
    public void Initialize(ActorContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (Interlocked.CompareExchange(ref _context, context, null) is not null)
            throw new InvalidOperationException("Actor context has already been initialized.");
    }

    /// <inheritdoc />
    public void Dispose() => _disposed = true;
}
