namespace Gloaming.Tenancy.EntityFrameworkCore;

/// <summary>A mapping or a write broke a rule of tenant ownership.</summary>
/// <remarks>It says nothing about membership or permission.</remarks>
public sealed class TenantOwnershipException : InvalidOperationException
{
    /// <summary>Creates the exception.</summary>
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

    /// <summary>The ownership rule that failed.</summary>
    public TenantOwnershipFailure Reason { get; }

    /// <summary>The name of the entity type in the model.</summary>
    public string EntityTypeName { get; }

    /// <summary>The ownership property, or null when none applies.</summary>
    public string? PropertyName { get; }
}
