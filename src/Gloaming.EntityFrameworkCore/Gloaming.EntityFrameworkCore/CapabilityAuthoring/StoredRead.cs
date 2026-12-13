namespace Gloaming.EntityFrameworkCore.CapabilityAuthoring;

/// <summary>The columns a stored read selects for one <see cref="StoredParticipant"/>.</summary>
public enum StoredRead
{
    /// <summary>
    /// Finds the row by key and selects every mapped column, so the saving role needs <c>SELECT</c>
    /// on all of them. Every property is compared.
    /// </summary>
    AllColumns = 1,

    /// <summary>
    /// Finds the row by key and selects only the key and the scalar properties EF marks as generated
    /// (any <c>ValueGenerated</c> other than <c>Never</c>), so the saving role needs <c>SELECT</c> on
    /// just those columns. Only those properties are compared. It suits a row whose other columns
    /// the saving role may not read, and whose insert returned the generated values that identify
    /// the write. The entity type must be one EF can query directly, not an owned type.
    /// </summary>
    KeyAndGenerated = 2,
}
