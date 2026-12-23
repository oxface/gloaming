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

// Keep the state-record type internal to the configured mapping rather than adding
// another generic argument to EventStore. The concrete binding owns the casts to it.
internal abstract class InlineAggregatePersistence<TAggregate, TStreamRecord>
    where TAggregate : class
    where TStreamRecord : class, IEventStreamRecord
{
    internal abstract Task<(TStreamRecord? Stream, IInlineStateRecord? State)> FindAsync(
        Guid id,
        CancellationToken token
    );
    internal abstract void Validate(TStreamRecord streamRecord, IInlineStateRecord? state);
    internal abstract TAggregate ToAggregate(IInlineStateRecord state);
    internal abstract IInlineStateRecord Encode(
        TStreamRecord streamRecord,
        IInlineStateRecord? observedRow,
        TAggregate aggregate,
        long version,
        DateTimeOffset recordedAt
    );
    internal abstract void AddOrUpdate(
        IInlineStateRecord? observedRow,
        IInlineStateRecord candidate
    );
}

internal sealed class InlineAggregatePersistence<TAggregate, TStreamRecord, TInlineStateRecord>
    : InlineAggregatePersistence<TAggregate, TStreamRecord>
    where TAggregate : class
    where TStreamRecord : class, IEventStreamRecord
    where TInlineStateRecord : class, IInlineStateRecord
{
    private readonly AggregateStateMapping<TAggregate, TInlineStateRecord> mapping;
    private readonly InlineStateReader<TStreamRecord, TInlineStateRecord> reader;
    private readonly InlineStateWriter<TStreamRecord, TInlineStateRecord> writer;

    internal InlineAggregatePersistence(
        DbContext database,
        AggregateStateMapping<TAggregate, TInlineStateRecord> mapping
    )
    {
        this.mapping = mapping;
        reader = new(database);
        writer = new(database, reader.StreamForeignKey);
    }

    internal override async Task<(TStreamRecord? Stream, IInlineStateRecord? State)> FindAsync(
        Guid id,
        CancellationToken token
    ) => await reader.FindWithStreamAsync(id, token);

    internal override void Validate(TStreamRecord streamRecord, IInlineStateRecord? state) =>
        reader.ValidateSnapshot(streamRecord, (TInlineStateRecord?)state);

    internal override TAggregate ToAggregate(IInlineStateRecord state) =>
        mapping.ToAggregate((TInlineStateRecord)state);

    internal override IInlineStateRecord Encode(
        TStreamRecord streamRecord,
        IInlineStateRecord? observedRow,
        TAggregate aggregate,
        long version,
        DateTimeOffset recordedAt
    )
    {
        var candidate = mapping.ToRow(aggregate);
        writer.PopulateMetadata(
            streamRecord,
            (TInlineStateRecord?)observedRow,
            candidate,
            version,
            recordedAt
        );
        return candidate;
    }

    internal override void AddOrUpdate(
        IInlineStateRecord? observedRow,
        IInlineStateRecord candidate
    ) => writer.AddOrUpdate((TInlineStateRecord?)observedRow, (TInlineStateRecord)candidate);
}
