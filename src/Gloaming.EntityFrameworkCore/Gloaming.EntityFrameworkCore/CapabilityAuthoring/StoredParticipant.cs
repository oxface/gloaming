using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace Gloaming.EntityFrameworkCore.CapabilityAuthoring;

/// <summary>
/// An <see cref="Microsoft.EntityFrameworkCore.EntityState.Unchanged"/> participant whose stored values
/// a save must read and compare in the original transaction.
/// </summary>
/// <param name="Entry">
/// The participant's entry in the saving context. The read finds its row by key and selects every
/// mapped column, so the saving role needs <c>SELECT</c> on all of them.
/// </param>
/// <param name="Comparison">
/// An optional override for comparing stored values with the entry's current values.
/// </param>
public sealed record StoredParticipant(EntityEntry Entry, PropertyComparison? Comparison = null);
