using System.Runtime.CompilerServices;
using Gloaming.EntityFrameworkCore.CapabilityAuthoring;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace Gloaming.CommandReceipts.EntityFrameworkCore.Postgres;

// Evidence belongs to the exact context lease and native transaction, not to a durable key.
internal sealed class ReceiptScope
{
    private static readonly StagedParticipation<Proposal> Participation = new(
        "command-receipt",
        ParticipationTransaction.NativeReadCommitted
    );

    // A lease's participation state is replaced with the lease, and its acquisition with it.
    private static readonly ConditionalWeakTable<
        ParticipationScope<Proposal>,
        object
    > Acquisitions = new();

    private readonly ParticipationScope<Proposal> scope;

    private ReceiptScope(ParticipationScope<Proposal> scope) => this.scope = scope;

    internal static ReceiptScope For(DbContext database) => new(Participation.For(database));

    internal bool Retained => scope.Proposals.Count != 0;

    internal void RequireTransaction(DbContext database) => scope.RequireTransaction(database);

    internal void Fail() => scope.Fail();

    // Returns false when this lease already acquired a command.
    internal bool Acquire() => Acquisitions.TryAdd(scope, Acquisitions);

    internal void Record(DbContext database, CommandReceiptRecord row) =>
        scope.Add(new(row, database.Entry(row).CurrentValues.Clone()));

    internal void Validate(DbContext database) =>
        scope.Verify(database, proposals => Tracked(database, proposals));

    internal Task ValidateAsync(DbContext database, CancellationToken cancellationToken) =>
        scope.VerifyAsync(database, proposals => Tracked(database, proposals), cancellationToken);

    private static List<StoredParticipant> Tracked(
        DbContext database,
        IReadOnlyList<Proposal> proposals
    )
    {
        foreach (var entry in database.ChangeTracker.Entries<CommandReceiptRecord>())
        {
            if (
                entry.State is EntityState.Modified or EntityState.Deleted
                || (
                    entry.State == EntityState.Added
                    && !proposals.Any(proposal => ReferenceEquals(proposal.Row, entry.Entity))
                )
            )
                throw new InvalidOperationException(
                    "Tracked receipts are append-only and must originate in an acquired attempt."
                );
        }

        List<StoredParticipant> unchanged = [];
        foreach (var proposal in proposals)
        {
            var entry = database.Entry(proposal.Row);
            if (entry.State is EntityState.Detached or EntityState.Deleted)
                throw new InvalidOperationException(
                    "The completed receipt must remain tracked with its business changes."
                );

            if (!ParticipantValues.Matches(entry.CurrentValues, proposal.Values))
                throw new InvalidOperationException(
                    "A retained receipt proposal was changed outside its attempt."
                );

            // Unchanged can mean a completed save, premature acceptance, or an undone savepoint.
            if (entry.State == EntityState.Unchanged)
                unchanged.Add(new(entry));
        }

        return unchanged;
    }

    private sealed record Proposal(CommandReceiptRecord Row, PropertyValues Values);
}
