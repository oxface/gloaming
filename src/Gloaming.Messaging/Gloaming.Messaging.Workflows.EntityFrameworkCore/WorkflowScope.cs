using Gloaming.EntityFrameworkCore.CapabilityAuthoring;
using Gloaming.Messaging.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace Gloaming.Messaging.Workflows.EntityFrameworkCore;

// Evidence belongs to the exact context lease and native transaction, not to a durable key.
internal sealed class WorkflowScope
{
    private static readonly StagedParticipation<Proposal> Participation = new(
        "workflow",
        ParticipationTransaction.Native,
        new Rules()
    );

    private readonly ParticipationScope<Proposal> scope;

    private WorkflowScope(ParticipationScope<Proposal> scope) => this.scope = scope;

    internal static WorkflowScope For(DbContext database) => new(Participation.For(database));

    internal void RequireTransaction() => scope.RequireTransaction();

    internal void Fail() => scope.Fail();

    internal bool Proposed(WorkflowInstanceRecord row) =>
        scope.Proposals.Any(proposal => ReferenceEquals(proposal.Row, row));

    // The request is inserted at once on the transaction, so only the process row is staged.
    internal void Record(DbContext database, WorkflowInstanceRecord row)
    {
        var process = database.Entry(row);
        process.DetectChanges();
        scope.Add(new(row, process.CurrentValues.Clone(), process.OriginalValues.Clone()));
    }

    internal void Validate() => scope.Verify();

    internal Task ValidateAsync(CancellationToken cancellationToken) =>
        scope.VerifyAsync(cancellationToken);

    private static List<StoredParticipant> Tracked(
        DbContext database,
        IReadOnlyList<Proposal> proposals
    )
    {
        foreach (var entry in database.ChangeTracker.Entries<WorkflowInstanceRecord>())
        {
            if (
                entry.State is EntityState.Added or EntityState.Modified or EntityState.Deleted
                && !proposals.Any(proposal => ReferenceEquals(proposal.Row, entry.Entity))
            )
                throw new InvalidOperationException(
                    "Workflow rows must be changed through their bound runner."
                );
        }

        List<StoredParticipant> unchanged = [];
        foreach (var proposal in proposals)
        {
            var entry = database.Entry(proposal.Row);
            if (entry.State is EntityState.Detached or EntityState.Deleted)
                throw new InvalidOperationException(
                    "A workflow proposal must remain in its originating native transaction."
                );

            if (!ParticipantValues.Matches(entry.CurrentValues, proposal.Values))
                throw new InvalidOperationException(
                    "A workflow proposal was changed outside its runner."
                );

            if (
                entry.State == EntityState.Modified
                && (
                    entry.Property(row => row.Version).OriginalValue
                        != (long)proposal.Values[nameof(WorkflowInstanceRecord.Version)]! - 1
                    || !Equals(
                        entry.Property(row => row.TenantKey).OriginalValue,
                        proposal.Values[nameof(WorkflowInstanceRecord.TenantKey)]
                    )
                )
            )
                throw new InvalidOperationException(
                    "The observed workflow concurrency tokens must not be changed."
                );

            if (
                entry.State == EntityState.Modified
                && !ParticipantValues.Matches(entry.OriginalValues, proposal.Original)
            )
                throw new InvalidOperationException(
                    "Preserve all observed workflow values so native column selection cannot omit a proposed turn."
                );

            if (entry.State == EntityState.Unchanged)
                unchanged.Add(new(entry));
        }

        return unchanged;
    }

    private sealed class Rules : IParticipationRules<Proposal>
    {
        public IEnumerable<StoredParticipant> Inspect(
            DbContext database,
            IReadOnlyList<Proposal> proposals
        ) => Tracked(database, proposals);
    }

    private sealed record Proposal(
        WorkflowInstanceRecord Row,
        PropertyValues Values,
        PropertyValues Original
    );
}
