using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace Gloaming.EntityFrameworkCore.CapabilityAuthoring;

/// <summary>
/// An <see cref="Microsoft.EntityFrameworkCore.EntityState.Unchanged"/> participant whose stored values
/// a save must read and compare in the original transaction.
/// </summary>
/// <param name="Entry">
/// The participant's entry in the saving context. The read finds its row by key and selects the
/// columns <paramref name="Read"/> names, so the saving role needs <c>SELECT</c> on them.
/// </param>
/// <param name="Comparison">
/// An optional override for comparing stored values with the entry's current values.
/// </param>
/// <param name="Read">The columns the read selects and compares; by default every mapped column.</param>
public sealed record StoredParticipant(
    EntityEntry Entry,
    IPropertyComparison? Comparison = null,
    StoredRead Read = StoredRead.AllColumns
);
