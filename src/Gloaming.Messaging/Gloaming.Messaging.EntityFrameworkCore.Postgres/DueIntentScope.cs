using System.Text.Json;
using Gloaming.EntityFrameworkCore.CapabilityAuthoring;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Gloaming.Messaging.EntityFrameworkCore.Postgres;

// Evidence belongs to the exact context lease and native transaction, not to a durable key.
internal sealed class DueIntentScope
{
    private static readonly StagedParticipation<Proposal> Participation = new(
        "due-intent",
        ParticipationTransaction.NativeReadCommitted
    );

    private readonly ParticipationScope<Proposal> scope;

    private DueIntentScope(ParticipationScope<Proposal> scope) => this.scope = scope;

    internal static DueIntentScope For(DbContext database) => new(Participation.For(database));

    internal void RequireTransaction(DbContext database) => scope.RequireTransaction(database);

    internal void Fail() => scope.Fail();

    internal void Record(
        DbContext database,
        DueIntentRecord row,
        bool inserted,
        OutboxMessageRecord? outgoing = null
    )
    {
        database.ChangeTracker.DetectChanges();
        scope.Add(
            new Proposal(
                row,
                inserted,
                database.Entry(row).CurrentValues.Clone(),
                outgoing,
                outgoing is null ? null : database.Entry(outgoing).CurrentValues.Clone()
            )
        );
    }

    internal void Validate(DbContext database, bool includeOutbox = true)
    {
        Prepare(database, includeOutbox);
        scope.Verify(database, proposals => Tracked(database, proposals));
    }

    internal async Task ValidateAsync(
        DbContext database,
        CancellationToken token,
        bool includeOutbox = true
    )
    {
        await PrepareAsync(database, includeOutbox, token);
        await scope.VerifyAsync(database, proposals => Tracked(database, proposals), token);
    }

    // Model and outbox checks run before the participation checks, and their failures latch too.
    private void Prepare(DbContext database, bool includeOutbox)
    {
        try
        {
            _ = new DueIntentStorage(database);
            if (includeOutbox)
                database.ValidateOutboxChanges();
        }
        catch
        {
            scope.Fail();
            throw;
        }
    }

    private async Task PrepareAsync(DbContext database, bool includeOutbox, CancellationToken token)
    {
        try
        {
            _ = new DueIntentStorage(database);
            if (includeOutbox)
                await database.ValidateOutboxChangesAsync(token);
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
        foreach (var entry in database.ChangeTracker.Entries<DueIntentRecord>())
        {
            if (
                entry.State != EntityState.Unchanged
                && !proposals.Any(proposal => ReferenceEquals(proposal.Row, entry.Entity))
            )
                throw new InvalidOperationException(
                    "Occurrence writes must originate in the selected due-intent operations."
                );
        }

        List<StoredParticipant> unchanged = [];
        foreach (var proposal in proposals)
        {
            var entry = database.Entry(proposal.Row);
            if (
                !ParticipantValues.Matches(entry.CurrentValues, proposal.Values)
                || (
                    proposal.Inserted
                    && entry.State is not (EntityState.Added or EntityState.Unchanged)
                )
                || (
                    !proposal.Inserted
                    && entry.State is not (EntityState.Modified or EntityState.Unchanged)
                )
            )
                throw new InvalidOperationException(
                    "Keep each immutable occurrence proposal tracked with its original values."
                );

            if (
                !proposal.Inserted
                && entry.State == EntityState.Modified
                && (
                    entry.Property(nameof(DueIntentRecord.State)).OriginalValue
                        is not DueIntentState.Pending
                    || entry.Properties.Any(property =>
                        property.IsModified
                        && property.Metadata.Name != nameof(DueIntentRecord.State)
                    )
                )
            )
                throw new InvalidOperationException(
                    "Only the locked pending occurrence may change its lifecycle."
                );

            if (entry.State == EntityState.Unchanged)
                unchanged.Add(new(entry, JsonText));

            if (proposal.Outgoing is not null)
            {
                var outgoing = database.Entry(proposal.Outgoing);
                if (
                    outgoing.State is not (EntityState.Added or EntityState.Unchanged)
                    || !ParticipantValues.MatchesExceptGenerated(
                        outgoing.CurrentValues,
                        proposal.OutgoingValues!
                    )
                )
                    throw new InvalidOperationException(
                        "Keep the original released outbox proposal tracked with its occurrence."
                    );

                if (outgoing.State == EntityState.Unchanged)
                    unchanged.Add(new(outgoing));
            }
        }

        return unchanged;
    }

    // The payload is jsonb text, which PostgreSQL normalizes on storage. Text the current reader
    // rejects can match only itself, so a retained value outside admission still verifies.
    private static bool? JsonText(IProperty property, object? actual, object? expected) =>
        (actual, expected) is (string left, string right) && property.GetColumnType() == "jsonb"
            ? string.Equals(left, right, StringComparison.Ordinal) || JsonTextEquals(left, right)
            : null;

    private static bool JsonTextEquals(string left, string right)
    {
        try
        {
            using var actual = JsonDocument.Parse(left);
            using var expected = JsonDocument.Parse(right);
            return JsonElement.DeepEquals(actual.RootElement, expected.RootElement);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private sealed record Proposal(
        DueIntentRecord Row,
        bool Inserted,
        PropertyValues Values,
        OutboxMessageRecord? Outgoing,
        PropertyValues? OutgoingValues
    );
}
