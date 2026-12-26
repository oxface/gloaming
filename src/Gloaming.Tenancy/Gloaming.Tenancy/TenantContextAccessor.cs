namespace Gloaming.Tenancy;

/// <summary>Holds the tenant context of one operation scope.</summary>
/// <remarks>The host initializes it once, before business work starts, and disposes it after all
/// the operation's branches finish. Concurrent reads are safe.</remarks>
public sealed class TenantContextAccessor
    : ITenantContextAccessor,
        ITenantContextInitializer,
        IDisposable
{
    private volatile TenantContext? _context;
    private volatile bool _disposed;

    /// <inheritdoc />
    public TenantContext Current
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            return _context
                ?? throw new InvalidOperationException("Tenant context has not been initialized.");
        }
    }

    /// <inheritdoc />
    public void Initialize(TenantContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (Interlocked.CompareExchange(ref _context, context, null) is not null)
            throw new InvalidOperationException("Tenant context has already been initialized.");
    }

    /// <inheritdoc />
    public void Dispose() => _disposed = true;
}
