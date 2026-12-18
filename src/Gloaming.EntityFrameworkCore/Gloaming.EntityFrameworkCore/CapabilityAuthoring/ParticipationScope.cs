using System.Collections.ObjectModel;
using Microsoft.EntityFrameworkCore;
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
    private readonly DbContext database;
    private IDbContextTransaction? transaction;
    private bool failed;

    internal ParticipationScope(
        string name,
        ParticipationTransaction requirement,
        DbContext database
    )
    {
        this.name = name;
        this.requirement = requirement;
        this.database = database;
        Lease = database.ContextId;
        Proposals = new ReadOnlyCollection<TProposal>(proposals);
    }

    internal DbContextId Lease { get; }

    /// <summary>The proposals staged in this lease, in staging order.</summary>
    public IReadOnlyList<TProposal> Proposals { get; }

    /// <summary>
    /// Checks the latch, the lease and the transaction requirement, and pins the current transaction
    /// wrapper on first use. Later calls require the same wrapper.
    /// </summary>
    /// <returns>The pinned transaction.</returns>
    /// <exception cref="InvalidOperationException">
    /// The state failed, its context is now in another lease, or the current transaction doesn't
    /// meet the requirement or isn't the pinned one. The state is then failed.
    /// </exception>
    public IDbContextTransaction RequireTransaction()
    {
        try
        {
            if (failed || Lease != database.ContextId)
                throw new InvalidOperationException(
                    $"Dispose failed or replaced {name} operation state."
                );

            var current = ParticipationTransactions.Current(database, requirement)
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
    /// <param name="inspect">
    /// The capability's tracked rules. It receives the proposals, throws
    /// <see cref="InvalidOperationException"/> for a write no proposal explains or a proposal whose
    /// tracked values changed, and returns the <see cref="EntityState.Unchanged"/> participants whose
    /// stored values must match.
    /// </param>
    /// <remarks>
    /// Checks the latch, then the lease, the pinned transaction and the requirement when proposals
    /// exist; runs <paramref name="inspect"/>; then reads each returned participant by key and
    /// compares every selected value with its current value. It detects no changes: the rules read
    /// the entry states that the save coordinator, the staging operations or the consumer detected,
    /// and the entities' current values. Returned participants without
    /// proposals also need a transaction that meets the requirement. A missing row fails. Any failure
    /// latches the state.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The save is rejected.</exception>
    public void Verify(Func<IReadOnlyList<TProposal>, IEnumerable<StoredParticipant>> inspect)
    {
        ArgumentNullException.ThrowIfNull(inspect);

        try
        {
            StoredParticipants.Read(name, Inspect(inspect));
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
    /// <param name="inspect">The capability's tracked rules, as for <see cref="Verify"/>.</param>
    /// <param name="cancellationToken">Cancels the stored reads; cancellation also latches the state.</param>
    /// <returns>A task that completes when the save is accepted.</returns>
    /// <exception cref="InvalidOperationException">The save is rejected.</exception>
    /// <exception cref="OperationCanceledException">
    /// The token was cancelled before or between reads; a provider may instead report a read it
    /// cancels while the command runs with its own exception.
    /// </exception>
    public async Task VerifyAsync(
        Func<IReadOnlyList<TProposal>, IEnumerable<StoredParticipant>> inspect,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(inspect);

        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            await StoredParticipants.ReadAsync(name, Inspect(inspect), cancellationToken);
        }
        catch
        {
            failed = true;
            throw;
        }
    }

    private List<StoredParticipant> Inspect(
        Func<IReadOnlyList<TProposal>, IEnumerable<StoredParticipant>> inspect
    )
    {
        if (failed)
            throw new InvalidOperationException(
                $"Dispose failed {name} operation state before recovery."
            );

        if (proposals.Count != 0 || Lease != database.ContextId)
            RequireTransaction();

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
                || !Enum.IsDefined(participant.Read)
            )
                throw new InvalidOperationException(
                    "Return only Unchanged participants tracked by the saving context, with a defined stored read."
                );
        }

        // Stored values are read in the transaction the requirement accepts, even without proposals.
        if (unchanged.Count != 0 && proposals.Count == 0)
            RequireTransaction();

        return unchanged;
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
