namespace Gloaming.Persistence.EntityFrameworkCore.Postgres;

/// <summary>
/// <see cref="TenantRowSecurityInventory.ApplyAsync"/> began the commit of its own transaction and
/// got no acknowledgment, so the policies may or may not be deployed.
/// </summary>
/// <remarks>
/// Running <see cref="TenantRowSecurityInventory.ApplyAsync"/> again is safe: it leaves the same
/// policies, whether or not the first commit reached the server. The
/// <see cref="Exception.InnerException"/> is what the commit threw. The caller's cancellation is not
/// a cause: it no longer applies once the commit begins.
/// </remarks>
public sealed class TenantRlsCommitNotConfirmedException : Exception
{
    /// <summary>Reports a deployment whose commit began and was not acknowledged.</summary>
    /// <param name="contextType">The type of the context whose model selects the tables.</param>
    /// <param name="commitFailure">The exception the commit threw.</param>
    public TenantRlsCommitNotConfirmedException(Type contextType, Exception commitFailure)
        : base(
            $"The commit of tenant row security for {contextType} was not confirmed; its policies may be deployed.",
            commitFailure
        ) => ContextType = contextType;

    /// <summary>The type of the context whose model selects the tables.</summary>
    public Type ContextType { get; }
}
