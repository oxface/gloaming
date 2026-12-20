using Gloaming.EntityFrameworkCore.CapabilityAuthoring;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace Gloaming.Messaging.Recurrence.EntityFrameworkCore.Postgres;

internal sealed class RecurrenceScope
{
    private static readonly StagedParticipation<Proposal> Participation = new(
        "recurrence",
        ParticipationTransaction.NativeReadCommitted,
        new Rules()
    );

    private readonly ParticipationScope<Proposal> scope;

    private RecurrenceScope(ParticipationScope<Proposal> scope) => this.scope = scope;

    internal static RecurrenceScope For(DbContext database) => new(Participation.For(database));

    internal void RequireTransaction() => scope.RequireTransaction();

    internal void Fail() => scope.Fail();

    internal void Record(DbContext database, RecurringIntentRecord row, bool inserted)
    {
        var entry = database.Entry(row);
        entry.DetectChanges();
        scope.Add(
            new(
                row,
                inserted,
                entry.CurrentValues.Clone(),
                inserted ? null : entry.OriginalValues.Clone()
            )
        );
    }

    internal void Validate(DbContext database)
    {
        Prepare(database);
        scope.Verify();
    }

    internal async Task ValidateAsync(DbContext database, CancellationToken token)
    {
        Prepare(database);
        await scope.VerifyAsync(token);
    }

    // The model check runs before the participation checks, and its failure latches too.
    private void Prepare(DbContext database)
    {
        try
        {
            _ = new RecurrenceStorage(database);
        }
        catch
        {
            scope.Fail();
            throw;
        }
    }

    private static List<StoredParticipant> Tracked(
        DbContext database,
        IReadOnlyList<Proposal> proposals
    )
    {
        foreach (var entry in database.ChangeTracker.Entries<RecurringIntentRecord>())
            if (
                entry.State != EntityState.Unchanged
                && !proposals.Any(proposal => ReferenceEquals(proposal.Row, entry.Entity))
            )
                throw new InvalidOperationException(
                    "Generation writes must originate in recurrence operations."
                );

        List<StoredParticipant> unchanged = [];
        foreach (var proposal in proposals)
        {
            var entry = database.Entry(proposal.Row);
            if (
                !ParticipantValues.Matches(entry.CurrentValues, proposal.Values)
                || proposal.Inserted
                    && entry.State is not (EntityState.Added or EntityState.Unchanged)
                || !proposal.Inserted
                    && entry.State is not (EntityState.Modified or EntityState.Unchanged)
            )
                throw new InvalidOperationException(
                    "Keep each exact recurrence progress proposal tracked with its finite participants."
                );

            if (
                !proposal.Inserted
                && entry.State == EntityState.Modified
                && (
                    !ParticipantValues.Matches(entry.OriginalValues, proposal.Original!)
                    || (long)entry.Property(nameof(RecurringIntentRecord.Revision)).OriginalValue!
                        != proposal.Row.Revision - 1
                    || entry.Properties.Any(property =>
                        property.IsModified
                        && property.Metadata.Name
                            is not (
                                nameof(RecurringIntentRecord.Revision)
                                or nameof(RecurringIntentRecord.Progress)
                                or nameof(RecurringIntentRecord.State)
                            )
                    )
                )
            )
                throw new InvalidOperationException(
                    "Only locked recurrence progress, lifecycle and its original revision may change."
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
        RecurringIntentRecord Row,
        bool Inserted,
        PropertyValues Values,
        PropertyValues? Original
    );
}
