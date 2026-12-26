namespace Gloaming.Tenancy.EntityFrameworkCore;

/// <summary>The tenant ownership rule that failed.</summary>
public enum TenantOwnershipFailure
{
    /// <summary>A write of a tenant-owned row has no owner value.</summary>
    MissingOwner = 1,

    /// <summary>The row's owner is not the operation tenant.</summary>
    ForeignOwner = 2,

    /// <summary>A tracked existing row has an owner other than its original one.</summary>
    OwnershipChanged = 3,

    /// <summary>The mapping is unsupported, or the saving context cannot supply the operation
    /// tenant.</summary>
    InvalidConfiguration = 4,
}
