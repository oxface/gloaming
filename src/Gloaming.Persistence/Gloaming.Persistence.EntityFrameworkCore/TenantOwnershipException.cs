namespace Gloaming.Persistence.EntityFrameworkCore;

/// <summary>Ownership validation failed; it conveys no membership or permission verdict.</summary>
public sealed class TenantOwnershipException : InvalidOperationException
{
    /// <summary>Reports a rejected mapping or write.</summary>
    /// <param name="reason">The ownership rule that failed.</param>
    /// <param name="entityTypeName">The mapped entity type's name.</param>
    /// <param name="propertyName">The mapped ownership property, or null when none applies.</param>
    /// <param name="detail">The end of the message: what failed, without any owner value.</param>
    public TenantOwnershipException(
        TenantOwnershipFailure reason,
        string entityTypeName,
        string? propertyName,
        string detail
    )
        : base($"Tenant ownership validation failed for '{entityTypeName}': {detail}")
    {
        Reason = reason;
        EntityTypeName = entityTypeName;
        PropertyName = propertyName;
    }

    /// <summary>The ownership rule that rejected the native proposal.</summary>
    public TenantOwnershipFailure Reason { get; }

    /// <summary>The native mapped entity type associated with the rejected proposal.</summary>
    public string EntityTypeName { get; }

    /// <summary>The mapped ownership property associated with the failure.</summary>
    public string? PropertyName { get; }
}
