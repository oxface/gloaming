using System.Collections.ObjectModel;
using System.Data.Common;
using System.Transactions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;

namespace Gloaming.EntityFrameworkCore.CapabilityAuthoring;

/// <summary>
/// One context lease's proposals, pinned transaction and failure latch for one capability.
/// </summary>
/// <typeparam name="TProposal">The capability's own proposal record.</typeparam>
/// <remarks>
/// Obtain it from <see cref="StagedParticipation{TProposal}.For"/>. Every check can only reject: a
/// failed staging operation or save-time verification latches the state until the lease is replaced,
/// and the caller rolls back, disposes the context and retries the whole operation with fresh state.
/// </remarks>
public sealed class ParticipationScope<TProposal>
    where TProposal : class
{
    private readonly List<TProposal> proposals = [];
    private readonly string name;
    private readonly ParticipationTransaction requirement;
    private IDbContextTransaction? transaction;
    private bool failed;

    internal ParticipationScope(
        string name,
        ParticipationTransaction requirement,
        DbContextId lease
    )
    {
        this.name = name;
        this.requirement = requirement;
        Lease = lease;
        Proposals = new ReadOnlyCollection<TProposal>(proposals);
    }

    internal DbContextId Lease { get; }

    /// <summary>The proposals staged in this lease, in staging order.</summary>
    public IReadOnlyList<TProposal> Proposals { get; }

    /// <summary>
    /// Checks the latch, the lease and the transaction requirement, and pins the current transaction
    /// wrapper on first use. Later calls require the same wrapper.
    /// </summary>
    /// <param name="database">The context whose lease owns this state.</param>
    /// <returns>The pinned transaction.</returns>
    /// <exception cref="InvalidOperationException">
    /// The state failed, belongs to another lease, or the current transaction doesn't meet the
    /// requirement or isn't the pinned one. The state is then failed.
    /// </exception>
    public IDbContextTransaction RequireTransaction(DbContext database)
    {
        ArgumentNullException.ThrowIfNull(database);

        try
        {
            if (failed || Lease != database.ContextId)
                throw new InvalidOperationException(
                    $"Dispose failed or replaced {name} operation state."
                );

            var current = Satisfying(database, requirement)
                ?? throw new InvalidOperationException(RequirementMessage());
            if (transaction is not null && !ReferenceEquals(transaction, current))
                throw new InvalidOperationException(
                    $"Save {name} proposals in their original native transaction."
                );

            transaction = current;
            return current;
        }
        catch
        {
            failed = true;
            throw;
        }
    }

    /// <summary>Records a proposal; call <see cref="RequireTransaction"/> first in the same operation.</summary>
    /// <param name="proposal">The capability's proposal, including any snapshot it compares at save.</param>
    public void Add(TProposal proposal)
    {
        ArgumentNullException.ThrowIfNull(proposal);

        proposals.Add(proposal);
    }

    /// <summary>Latches the state after a failed staging operation, so every later save in this lease fails.</summary>
    public void Fail() => failed = true;

    /// <summary>
    /// Verifies a save with native synchronous reads.
    /// </summary>
    /// <param name="database">The saving context.</param>
    /// <param name="inspect">
    /// The capability's tracked rules. It receives the proposals, throws
    /// <see cref="InvalidOperationException"/> for a write no proposal explains or a proposal whose
    /// tracked values changed, and returns the <see cref="EntityState.Unchanged"/> participants whose
    /// stored values must match.
    /// </param>
    /// <remarks>
    /// Detects changes; checks the latch, then the lease, the pinned transaction and the requirement
    /// when proposals exist; runs <paramref name="inspect"/>; then reads each returned participant by
    /// key and compares every selected value with its current value. Returned participants without
    /// proposals also need a transaction that meets the requirement. A missing row fails. Any failure
    /// latches the state.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The save is rejected.</exception>
    public void Verify(
        DbContext database,
        Func<IReadOnlyList<TProposal>, IEnumerable<StoredParticipant>> inspect
    )
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(inspect);

        try
        {
            foreach (var participant in Inspect(database, inspect))
                RequireStored(participant, participant.Entry.GetDatabaseValues());
        }
        catch
        {
            failed = true;
            throw;
        }
    }

    /// <summary>
    /// Verifies a save as <see cref="Verify"/> does, with cancellable native asynchronous reads.
    /// </summary>
    /// <param name="database">The saving context.</param>
    /// <param name="inspect">The capability's tracked rules, as for <see cref="Verify"/>.</param>
    /// <param name="cancellationToken">Cancels the stored reads; cancellation also latches the state.</param>
    /// <returns>A task that completes when the save is accepted.</returns>
    /// <exception cref="InvalidOperationException">The save is rejected.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    public async Task VerifyAsync(
        DbContext database,
        Func<IReadOnlyList<TProposal>, IEnumerable<StoredParticipant>> inspect,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(inspect);

        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            foreach (var participant in Inspect(database, inspect))
                RequireStored(
                    participant,
                    await participant.Entry.GetDatabaseValuesAsync(cancellationToken)
                );
        }
        catch
        {
            failed = true;
            throw;
        }
    }

    private List<StoredParticipant> Inspect(
        DbContext database,
        Func<IReadOnlyList<TProposal>, IEnumerable<StoredParticipant>> inspect
    )
    {
        database.ChangeTracker.DetectChanges();
        if (failed)
            throw new InvalidOperationException(
                $"Dispose failed {name} operation state before recovery."
            );

        if (proposals.Count != 0 || Lease != database.ContextId)
            RequireTransaction(database);

        List<StoredParticipant> unchanged =
        [
            .. inspect(Proposals)
                ?? throw new InvalidOperationException(
                    "Return the Unchanged participants, or none, from the capability's rules."
                ),
        ];
        foreach (var participant in unchanged)
        {
            if (
                participant?.Entry is null
                || !ReferenceEquals(participant.Entry.Context, database)
                || participant.Entry.State != EntityState.Unchanged
            )
                throw new InvalidOperationException(
                    "Return only Unchanged participants tracked by the saving context."
                );
        }

        // Stored values are read in the transaction the requirement accepts, even without proposals.
        if (unchanged.Count != 0 && proposals.Count == 0)
            RequireTransaction(database);

        return unchanged;
    }

    private void RequireStored(StoredParticipant participant, PropertyValues? stored)
    {
        // Unchanged may be a genuine earlier save, premature acceptance or a rolled-back savepoint.
        if (
            stored is null
            || !ParticipantValues.Matches(
                stored,
                participant.Entry.CurrentValues,
                participant.Comparison
            )
        )
            throw new InvalidOperationException(
                $"An unchanged {name} participant must already match stored values in the original transaction."
            );
    }

    // Core EF exposes the native transaction through the same accessor as the relational
    // GetDbTransaction extension, and enlistment through GetEnlistedTransaction.
    private static IDbContextTransaction? Satisfying(
        DbContext database,
        ParticipationTransaction requirement
    )
    {
        if (
            database.Database.CurrentTransaction is not { } current
            || current
                is not IInfrastructure<DbTransaction> { Instance: { Connection: not null } native }
        )
            return null;

        if (
            requirement != ParticipationTransaction.Pinned
            && (
                Transaction.Current is not null
                || database.Database.GetEnlistedTransaction() is not null
            )
        )
            return null;

        if (
            requirement == ParticipationTransaction.NativeReadCommitted
            && native.IsolationLevel != System.Data.IsolationLevel.ReadCommitted
        )
            return null;

        return current;
    }

    private string RequirementMessage() =>
        requirement switch
        {
            ParticipationTransaction.Pinned =>
                $"Use the original active native transaction for {name} operations.",
            ParticipationTransaction.Native =>
                $"Use the original active native transaction, with no ambient or enlisted transaction, for {name} operations.",
            _ =>
                $"Use the original active native ReadCommitted transaction, with no ambient or enlisted transaction, for {name} operations.",
        };
}
