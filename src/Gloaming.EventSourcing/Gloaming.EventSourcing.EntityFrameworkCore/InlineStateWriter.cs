using System.Collections;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Gloaming.EventSourcing.EntityFrameworkCore;

internal sealed class InlineStateWriter<TStreamRecord, TInlineStateRecord>
    where TStreamRecord : class, IEventStreamRecord
    where TInlineStateRecord : class, IInlineStateRecord
{
    private readonly DbContext _database;
    private readonly IForeignKey _streamForeignKey;

    // The state row's navigations that a mapping can fill. EF adds one without a member for a
    // many-to-many that is mapped from the other side.
    private readonly INavigationBase[] _navigations;

    internal InlineStateWriter(DbContext database, IForeignKey streamForeignKey)
    {
        _database = database;
        _streamForeignKey = streamForeignKey;
        var row = streamForeignKey.DeclaringEntityType;
        _navigations = row.GetNavigations()
            .Concat<INavigationBase>(row.GetSkipNavigations())
            .Where(navigation => !navigation.IsShadowProperty())
            .ToArray();
    }

    // Runs before anything is tracked, so a refusal here leaves the context as it was.
    internal void PopulateMetadata(
        TStreamRecord streamRecord,
        TInlineStateRecord? observedRow,
        TInlineStateRecord candidate,
        long version,
        DateTimeOffset recordedAt
    )
    {
        if (candidate is null)
            throw new InvalidOperationException("AggregateStateMapping.ToRow returned null.");
        if (
            ReferenceEquals(observedRow, candidate)
            || _database.Entry(candidate).State != EntityState.Detached
        )
            throw new InvalidOperationException("State mapping must return a fresh detached row.");

        RequireEmptyNavigations(candidate);

        for (int index = 0; index < _streamForeignKey.Properties.Count; index++)
            _streamForeignKey
                .Properties[index]
                .PropertyInfo!.SetValue(
                    candidate,
                    _streamForeignKey
                        .PrincipalKey.Properties[index]
                        .PropertyInfo!.GetValue(streamRecord)
                );
        candidate.Version = version;
        candidate.RecordedAt = recordedAt;
        if (observedRow is not null && _database.Entry(observedRow).State != EntityState.Detached)
            throw new InvalidOperationException("Use an untracked state observation.");

        var keyValues = _streamForeignKey.Properties.Select(property =>
            property.PropertyInfo!.GetValue(candidate)
        );
        if (
            _database
                .ChangeTracker.Entries<TInlineStateRecord>()
                .Any(entry =>
                    keyValues.SequenceEqual(
                        InlineStateMetadata.Values(entry, _streamForeignKey.Properties)
                    )
                )
        )
            throw new InvalidOperationException(
                "The observed state row must not already be tracked."
            );
    }

    internal TInlineStateRecord AddOrUpdate(
        TInlineStateRecord? observedRow,
        TInlineStateRecord candidate
    )
    {
        if (observedRow is null)
        {
            _database.Set<TInlineStateRecord>().Add(candidate);
            return candidate;
        }

        long observedVersion = observedRow.Version;
        // Attached as it was read, so that EF's UPDATE checks the version that was read.
        _database.Set<TInlineStateRecord>().Attach(observedRow);
        _database.Entry(observedRow).CurrentValues.SetValues(candidate);

        // ToAggregate saw the observed row, so ToRow can hand back an object of it that was changed
        // in place. EF compares the two rows and sees no change there, so every column is written.
        // A rebuild shows the row to no mapping, so EF's comparison is enough there.
        if (candidate.Version != observedVersion)
            _database.Entry(observedRow).State = EntityState.Modified;

        return observedRow;
    }

    // AddOrUpdate copies no navigation, so what the mapping put in one would be lost at a later
    // append.
    private void RequireEmptyNavigations(TInlineStateRecord candidate)
    {
        var filled = _navigations.FirstOrDefault(navigation =>
            navigation.GetGetter().GetClrValueUsingContainingEntity(candidate) is { } value
            && (!navigation.IsCollection || ((IEnumerable)value).Cast<object>().Any())
        );
        if (filled is not null)
            throw new InvalidOperationException(
                $"State mapping must leave {typeof(TInlineStateRecord).Name}.{filled.Name} empty, "
                    + "because a later append would not save it. Set a reference's foreign key property instead."
            );
    }
}
