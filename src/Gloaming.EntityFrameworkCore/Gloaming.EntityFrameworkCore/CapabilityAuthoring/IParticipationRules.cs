using Microsoft.EntityFrameworkCore;

namespace Gloaming.EntityFrameworkCore.CapabilityAuthoring;

/// <summary>A capability's tracked save rules, which its participation runs at verification.</summary>
/// <typeparam name="TProposal">The capability's own proposal record.</typeparam>
public interface IParticipationRules<TProposal>
    where TProposal : class
{
    /// <summary>Checks the saving context's tracked writes against the staged proposals.</summary>
    /// <param name="database">The saving context.</param>
    /// <param name="proposals">The proposals staged in the context's current lease, in staging order.</param>
    /// <returns>
    /// The <see cref="EntityState.Unchanged"/> participants whose stored values must match, or
    /// none.
    /// </returns>
    /// <exception cref="InvalidOperationException">
    /// A tracked write no proposal explains, or a proposal whose tracked values changed.
    /// </exception>
    IEnumerable<StoredParticipant> Inspect(DbContext database, IReadOnlyList<TProposal> proposals);
}
