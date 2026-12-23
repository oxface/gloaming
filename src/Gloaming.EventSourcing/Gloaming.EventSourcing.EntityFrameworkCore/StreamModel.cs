using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Gloaming.EventSourcing.EntityFrameworkCore;

// The rules for how a stream's rows are mapped, shared by every component that reads the model.
internal static class StreamModel
{
    // The row type's one foreign key to the complete stream primary key.
    internal static IForeignKey StreamForeignKey(IModel model, Type streamType, Type rowType)
    {
        var stream = model.FindEntityType(streamType)
            ?? throw new InvalidOperationException($"Map the stream record {streamType.Name}.");
        var row = model.FindEntityType(rowType)
            ?? throw new InvalidOperationException($"Map the stream's row {rowType.Name}.");
        var streamKey = stream.FindPrimaryKey()
            ?? throw new InvalidOperationException("Map the complete stream primary key.");

        return row.GetForeignKeys().SingleOrDefault(key => key.PrincipalKey == streamKey)
            ?? throw new InvalidOperationException(
                $"{rowType.Name} must reference the complete stream primary key."
            );
    }

    internal static bool IsUnconvertedMember(IReadOnlyProperty property) =>
        property.PropertyInfo is not null
        && property.GetValueConverter() is null
        && property.GetProviderClrType() is null;

    internal static bool IsOrdinaryEntity(IReadOnlyEntityType entity) =>
        entity.BaseType is null
        && !entity.GetDerivedTypes().Any()
        && !entity.IsOwned()
        && !entity.GetMappingFragments().Any()
        && entity.GetViewName() is null;
}
