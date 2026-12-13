using System.Text.Json;
using Gloaming.EntityFrameworkCore.CapabilityAuthoring;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Gloaming.Messaging.EntityFrameworkCore.Postgres;

internal sealed class ContributionScope
{
    private static readonly StagedParticipation<Proposal> Participation = new(
        "contribution",
        ParticipationTransaction.NativeReadCommitted
    );

    private readonly ParticipationScope<Proposal> scope;

    private ContributionScope(ParticipationScope<Proposal> scope) => this.scope = scope;

    internal static ContributionScope For(DbContext database) => new(Participation.For(database));

    internal void RequireTransaction(DbContext database) => scope.RequireTransaction(database);

    internal void Fail() => scope.Fail();

    internal void Record(DbContext database, object entity, bool inserted)
    {
        database.ChangeTracker.DetectChanges();
        scope.Add(
            new(
                entity,
                inserted,
                database.Entry(entity).CurrentValues.Clone(),
                inserted ? null : database.Entry(entity).OriginalValues.Clone()
            )
        );
    }

    internal void Validate(DbContext database)
    {
        Prepare(database);
        scope.Verify(database, proposals => Tracked(database, proposals));
    }

    internal async Task ValidateAsync(DbContext database, CancellationToken token)
    {
        Prepare(database);
        await scope.VerifyAsync(database, proposals => Tracked(database, proposals), token);
    }

    // The model check runs before the participation checks, and its failure latches too.
    private void Prepare(DbContext database)
    {
        try
        {
            _ = new ContributionStorage(database);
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
        foreach (
            var entry in database
                .ChangeTracker.Entries()
                .Where(entry => entry.Entity is ContributionSetRecord or ContributionRecord)
        )
            if (
                entry.State != EntityState.Unchanged
                && !proposals.Any(proposal => ReferenceEquals(proposal.Entity, entry.Entity))
            )
                throw new InvalidOperationException(
                    "Contribution writes must originate in the selected set operations."
                );

        List<StoredParticipant> unchanged = [];
        foreach (var proposal in proposals)
        {
            var entry = database.Entry(proposal.Entity);
            bool matches =
                proposal.Entity is OutboxMessageRecord
                    ? ParticipantValues.MatchesExceptGenerated(
                        entry.CurrentValues,
                        proposal.Values,
                        JsonText
                    )
                    : ParticipantValues.Matches(entry.CurrentValues, proposal.Values, JsonText);
            if (
                !matches
                || proposal.Inserted
                    && entry.State is not (EntityState.Added or EntityState.Unchanged)
                || !proposal.Inserted
                    && entry.State is not (EntityState.Modified or EntityState.Unchanged)
            )
                throw new InvalidOperationException(
                    "Keep every exact contribution, generation and outgoing proposal tracked in the same native save."
                );

            if (
                !proposal.Inserted
                && entry.State == EntityState.Modified
                && (
                    !ParticipantValues.Matches(entry.OriginalValues, proposal.Original!, JsonText)
                    || (long)entry.Property(nameof(ContributionSetRecord.Revision)).OriginalValue!
                        != ((ContributionSetRecord)proposal.Entity).Revision - 1
                    || entry.Properties.Any(property =>
                        property.IsModified
                        && property.Metadata.Name
                            is not (
                                nameof(ContributionSetRecord.Revision)
                                or nameof(ContributionSetRecord.State)
                            )
                    )
                )
            )
                throw new InvalidOperationException(
                    "Only locked contribution-set lifecycle and its original native revision may advance."
                );

            if (entry.State == EntityState.Unchanged)
                unchanged.Add(new(entry, JsonText));
        }

        return unchanged;
    }

    // Retained definitions and content are jsonb text, which PostgreSQL normalizes on storage.
    private static bool? JsonText(IProperty property, object? actual, object? expected) =>
        (actual, expected) is (string left, string right) && property.GetColumnType() == "jsonb"
            ? JsonTextEquals(left, right)
            : null;

    private static bool JsonTextEquals(string left, string right)
    {
        var options = new JsonDocumentOptions { MaxDepth = ContributionEnvelope.Json.MaxDepth };
        using var actual = JsonDocument.Parse(left, options);
        using var expected = JsonDocument.Parse(right, options);
        return JsonElement.DeepEquals(actual.RootElement, expected.RootElement);
    }

    private sealed record Proposal(
        object Entity,
        bool Inserted,
        PropertyValues Values,
        PropertyValues? Original
    );
}
