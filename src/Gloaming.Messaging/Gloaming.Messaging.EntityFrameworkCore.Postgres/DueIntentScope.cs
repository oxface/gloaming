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
        ParticipationTransaction.NativeReadCommitted,
        new Rules()
    );

    private readonly ParticipationScope<Proposal> scope;

    private DueIntentScope(ParticipationScope<Proposal> scope) => this.scope = scope;

    internal static DueIntentScope For(DbContext database) => new(Participation.For(database));

    internal void RequireTransaction() => scope.RequireTransaction();

    internal void Fail() => scope.Fail();

    internal void Record(DbContext database, DueIntentRecord row, bool inserted)
    {
        var entry = database.Entry(row);
        entry.DetectChanges();
        scope.Add(new Proposal(row, inserted, entry.CurrentValues.Clone()));
    }

    // A release inserts its outbox row at once on the transaction, so no outbox row is staged here.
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
            _ = new DueIntentStorage(database);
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
                unchanged.Add(new(entry, JsonText.Instance));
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

    // The payload is jsonb text, which PostgreSQL normalizes on storage. Text the current reader
    // rejects can match only itself, so a retained value outside admission still verifies.
    private sealed class JsonText : IPropertyComparison
    {
        internal static readonly JsonText Instance = new();

        public bool? Matches(IProperty metadata, object? actual, object? expected) =>
            (actual, expected) is (string left, string right) && metadata.GetColumnType() == "jsonb"
                ? string.Equals(left, right, StringComparison.Ordinal)
                    || JsonTextEquals(left, right)
                : null;
    }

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

    private sealed record Proposal(DueIntentRecord Row, bool Inserted, PropertyValues Values);
}
