namespace Gloaming.Tenancy;

/// <summary>
/// A scope-owned context holder. Consumers establish it before starting business work
/// and dispose it after all operation branches finish. Reads are safe to perform concurrently.
/// </summary>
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
