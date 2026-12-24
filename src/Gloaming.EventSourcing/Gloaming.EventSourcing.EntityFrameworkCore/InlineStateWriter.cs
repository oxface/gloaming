using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Gloaming.EventSourcing.EntityFrameworkCore;

internal sealed class InlineStateWriter<TStreamRecord, TInlineStateRecord>(
    DbContext database,
    IForeignKey streamForeignKey
)
    where TStreamRecord : class, IEventStreamRecord
    where TInlineStateRecord : class, IInlineStateRecord
{
    // Fill persistence metadata on a detached encoding before any unit-of-work mutation.
    internal void PopulateMetadata(
        TStreamRecord streamRecord,
        TInlineStateRecord? observedRow,
        TInlineStateRecord candidate,
        long version,
        DateTimeOffset recordedAt
    )
    {
        ArgumentNullException.ThrowIfNull(candidate);
        if (
            ReferenceEquals(observedRow, candidate)
            || database.Entry(candidate).State != EntityState.Detached
        )
            throw new InvalidOperationException("State mapping must return a fresh detached row.");
        for (int index = 0; index < streamForeignKey.Properties.Count; index++)
            streamForeignKey
                .Properties[index]
                .PropertyInfo!.SetValue(
                    candidate,
                    streamForeignKey
                        .PrincipalKey.Properties[index]
                        .PropertyInfo!.GetValue(streamRecord)
                );
        candidate.Version = version;
        candidate.RecordedAt = recordedAt;
        if (observedRow is not null && database.Entry(observedRow).State != EntityState.Detached)
            throw new InvalidOperationException("Use an untracked state observation.");
        var keyValues = streamForeignKey.Properties.Select(property =>
            property.PropertyInfo!.GetValue(candidate)
        );
        if (
            database
                .ChangeTracker.Entries<TInlineStateRecord>()
                .Any(entry =>
                    keyValues.SequenceEqual(
                        InlineStateMetadata.Values(entry, streamForeignKey.Properties)
                    )
                )
        )
            throw new InvalidOperationException(
                "The observed state row must not already be tracked."
            );
    }

    // Track encoded state; aggregate evolution has already happened in consumer domain code.
    internal TInlineStateRecord AddOrUpdate(
        TInlineStateRecord? observedRow,
        TInlineStateRecord candidate
    )
    {
        if (observedRow is null)
        {
            database.Set<TInlineStateRecord>().Add(candidate);
            return candidate;
        }
        // Attach the observation first so EF retains the version used by the native UPDATE predicate.
        database.Set<TInlineStateRecord>().Attach(observedRow);
        database.Entry(observedRow).CurrentValues.SetValues(candidate);
        return observedRow;
    }
}
