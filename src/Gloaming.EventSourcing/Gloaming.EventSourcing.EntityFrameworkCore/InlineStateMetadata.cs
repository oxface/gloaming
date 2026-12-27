using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Gloaming.EventSourcing.EntityFrameworkCore;

internal static class InlineStateMetadata
{
    internal static IForeignKey StreamForeignKey(IModel model, Type streamType, Type rowType)
    {
        var streamForeignKey = StreamModel.StreamForeignKey(model, streamType, rowType);
        var row = model.FindEntityType(rowType)!;
        if (
            model.FindEntityType(streamType)!.BaseType is not null
            || !StreamModel.IsOrdinaryEntity(row)
        )
            throw new InvalidOperationException("Use ordinary independent inline row types.");

        // InlineStateWriter copies the new row's properties onto the row that was read, and EF counts
        // an owned type as a navigation.
        var owned = row.GetNavigations()
            .FirstOrDefault(navigation => navigation.TargetEntityType.IsOwned());
        if (owned is not null)
            throw new InvalidOperationException(
                $"{rowType.Name}.{owned.Name} is an owned type, which a later append does not save. "
                    + "Map it with ComplexProperty."
            );

        if (!streamForeignKey.Properties.SequenceEqual(row.FindPrimaryKey()?.Properties ?? []))
            throw new InvalidOperationException("Use one inline row per complete stream key.");

        if (!streamForeignKey.Properties.All(StreamModel.IsUnconvertedMember))
            throw new InvalidOperationException("Use mapped unconverted inline keys.");

        if (
            row.FindProperty(nameof(IInlineStateRecord.Version))
                is not {
                    IsConcurrencyToken: true,
                    ValueGenerated: ValueGenerated.Never,
                    ClrType: var versionType
                }
            || versionType != typeof(long)
            || row.FindProperty(nameof(IInlineStateRecord.RecordedAt))?.ClrType
                != typeof(DateTimeOffset)
        )
            throw new InvalidOperationException(
                "Map inline version as an EF concurrency token and recorded time."
            );

        return streamForeignKey;
    }

    internal static object?[] Values(EntityEntry entry, IReadOnlyList<IProperty> properties) =>
        properties.Select(property => entry.Property(property.Name).CurrentValue).ToArray();
}
