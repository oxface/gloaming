using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.EntityFrameworkCore.CapabilityAuthoring;

/// <summary>
/// Associates a capability's staged proposals with one context lease and its native transaction.
/// </summary>
/// <typeparam name="TProposal">The capability's own proposal record.</typeparam>
/// <remarks>
/// <para>
/// A capability keeps its instance private, so other code can add no proposal to it and present no
/// evidence its save guard accepts. A context lease is one use of a <see cref="DbContext"/> instance,
/// identified by <see cref="DbContext.ContextId"/>; a pooled instance receives a new lease each time
/// it is rented, and <see cref="For"/> then replaces the state the earlier lease left.
/// </para>
/// <para>
/// The capability's staging operations call <see cref="ParticipationScope{TProposal}.RequireTransaction"/>
/// before they stage, <see cref="ParticipationScope{TProposal}.Add"/> for each proposal and
/// <see cref="ParticipationScope{TProposal}.Fail"/> when they fail. Its save guard calls
/// <see cref="ParticipationScope{TProposal}.Verify"/> or
/// <see cref="ParticipationScope{TProposal}.VerifyAsync"/>, which run the capability's rules.
/// </para>
/// </remarks>
public sealed class StagedParticipation<TProposal>
    where TProposal : class
{
    private readonly ConditionalWeakTable<DbContext, ParticipationScope<TProposal>> scopes = new();
    private readonly string name;
    private readonly ParticipationTransaction requirement;
    private readonly IParticipationRules<TProposal> rules;

    /// <summary>Creates the participation state of one capability.</summary>
    /// <param name="name">
    /// Names the capability's operations in failure messages, for example <c>due-intent</c>.
    /// </param>
    /// <param name="requirement">The native transaction the capability's operations and saves require.</param>
    /// <param name="rules">The capability's tracked save rules, which every verification runs.</param>
    public StagedParticipation(
        string name,
        ParticipationTransaction requirement,
        IParticipationRules<TProposal> rules
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (!Enum.IsDefined(requirement))
            throw new ArgumentOutOfRangeException(nameof(requirement));
        ArgumentNullException.ThrowIfNull(rules);

        this.name = name;
        this.requirement = requirement;
        this.rules = rules;
    }

    /// <summary>Returns the state of the context's current lease, replacing state an earlier lease left.</summary>
    /// <param name="database">The context whose lease owns the state.</param>
    /// <returns>The current lease's state.</returns>
    public ParticipationScope<TProposal> For(DbContext database)
    {
        ArgumentNullException.ThrowIfNull(database);

        var lease = database.ContextId;
        if (scopes.TryGetValue(database, out var scope) && scope.Lease == lease)
            return scope;

        scope = new(name, requirement, rules, database);
        scopes.AddOrUpdate(database, scope);
        return scope;
    }
}
