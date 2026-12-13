using Gloaming.EntityFrameworkCore.CapabilityAuthoring;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Storage;

namespace Gloaming.EventSourcing.EntityFrameworkCore;

// Only provided replay may replace inline state without appending facts. The shared API keeps the
// lease, the pinned transaction, the latch and stored reads; this capability keeps its proposal,
// the whole-tracker rule, one write per lease and conflict identity. Consumers still own commit.
internal sealed class MaintenanceScope
{
    private static readonly StagedParticipation<Proposal> Participation = new(
        "event-sourcing maintenance",
        ParticipationTransaction.Pinned
    );

    private readonly ParticipationScope<Proposal> scope;

    private MaintenanceScope(ParticipationScope<Proposal> scope) => this.scope = scope;

    internal static MaintenanceScope For(DbContext database) => new(Participation.For(database));

    internal bool HasWrite => scope.Proposals.Count != 0;

    internal IDbContextTransaction RequireTransaction(DbContext database) =>
        scope.RequireTransaction(database);

    internal void Fail() => scope.Fail();

    internal void Record(
        DbContext database,
        IEventStreamRecord header,
        IInlineStateRecord state,
        IDbContextTransaction transaction
    )
    {
        database.ChangeTracker.DetectChanges();
        scope.Add(new(database.Entry(header), database.Entry(state), transaction));
    }

    // Returns whether this lease holds a maintenance write, which replaces append validation.
    internal bool Validate(DbContext database)
    {
        scope.Verify(database, proposals => Tracked(database, proposals));
        return HasWrite;
    }

    internal async Task<bool> ValidateAsync(DbContext database, CancellationToken cancellationToken)
    {
        // Without a write there is nothing to read: check the latch without letting a cancelled
        // token latch a lease that only appends.
        if (!HasWrite)
            return Validate(database);

        await scope.VerifyAsync(
            database,
            proposals => Tracked(database, proposals),
            cancellationToken
        );
        return HasWrite;
    }

    internal async Task RequireAsync(
        DbContext database,
        Guid id,
        IDbContextTransaction transaction,
        CancellationToken cancellationToken
    )
    {
        if (
            scope.Proposals is not [var write]
            || !ReferenceEquals(write.Transaction, transaction)
            || write.Header.Entity is not IEventStreamRecord header
            || header.Id != id
        )
        {
            scope.Fail();
            throw new InvalidOperationException(
                "The provided rebuilder must stage this target in the selected native context/transaction."
            );
        }

        await ValidateAsync(database, cancellationToken);
    }

    internal bool IsConflict(
        DbContext database,
        IDbContextTransaction transaction,
        DbUpdateConcurrencyException failure
    ) =>
        scope.Proposals is [var write]
        && ReferenceEquals(write.Transaction, transaction)
        && failure.Entries.Count > 0
        && failure.Entries.All(entry =>
            ReferenceEquals(entry.Context, database)
            && (
                ReferenceEquals(entry.Entity, write.Header.Entity)
                || ReferenceEquals(entry.Entity, write.State.Entity)
            )
        );

    private static List<StoredParticipant> Tracked(
        DbContext database,
        IReadOnlyList<Proposal> proposals
    )
    {
        if (proposals is not [var write])
            return [];

        EntityEntry[] entries = database.ChangeTracker.Entries().ToArray();
        if (
            entries.Length != 2
            || !entries.Any(entry => ReferenceEquals(entry.Entity, write.Header.Entity))
            || !entries.Any(entry => ReferenceEquals(entry.Entity, write.State.Entity))
        )
            throw new InvalidOperationException(
                "Save the exact maintenance header/state in its original transaction."
            );

        List<StoredParticipant> unchanged = [];
        foreach (var entry in entries)
        {
            if (
                entry.State
                is not (EntityState.Added or EntityState.Modified or EntityState.Unchanged)
            )
                throw new InvalidOperationException(
                    "The maintenance replacement must remain tracked."
                );

            RequireValues(entry.CurrentValues, write.Values(entry));
            if (entry.State == EntityState.Modified)
                RequireValues(entry.OriginalValues, write.OriginalValues(entry));
            if (entry.State == EntityState.Unchanged)
                unchanged.Add(new(entry));
        }

        if (
            write.Header.State == EntityState.Modified
            && write.Header.Properties.Any(property =>
                property.IsModified
                && property.Metadata.Name != nameof(IEventStreamRecord.ConcurrencyStamp)
            )
        )
            throw new InvalidOperationException(
                "Repair changes only the concurrency stamp, preserving its observed original values."
            );

        // Unchanged may be a healthy observed row, an acknowledged save, premature acceptance,
        // or a save undone by a savepoint. Only native stored values establish participation.
        return unchanged;
    }

    private static void RequireValues(PropertyValues actual, PropertyValues expected)
    {
        if (!ParticipantValues.Matches(actual, expected))
            throw new InvalidOperationException(
                "Maintenance participants must retain their reconstructed values."
            );
    }

    private sealed class Proposal(
        EntityEntry header,
        EntityEntry state,
        IDbContextTransaction transaction
    )
    {
        internal EntityEntry Header { get; } = header;
        internal EntityEntry State { get; } = state;
        internal IDbContextTransaction Transaction { get; } = transaction;
        private PropertyValues HeaderValues { get; } = header.CurrentValues.Clone();
        private PropertyValues StateValues { get; } = state.CurrentValues.Clone();
        private PropertyValues HeaderOriginalValues { get; } = header.OriginalValues.Clone();
        private PropertyValues StateOriginalValues { get; } = state.OriginalValues.Clone();

        internal PropertyValues Values(EntityEntry entry) =>
            ReferenceEquals(entry.Entity, Header.Entity) ? HeaderValues : StateValues;

        internal PropertyValues OriginalValues(EntityEntry entry) =>
            ReferenceEquals(entry.Entity, Header.Entity)
                ? HeaderOriginalValues
                : StateOriginalValues;
    }
}
