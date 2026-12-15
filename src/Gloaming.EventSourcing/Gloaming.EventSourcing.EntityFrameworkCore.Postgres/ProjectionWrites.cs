using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;

namespace Gloaming.EventSourcing.EntityFrameworkCore.Postgres;

// Keep selected outputs and their native evidence together. Tracker acceptance is not storage evidence.
internal sealed class ProjectionWrites
{
    // Npgsql binds at most 65,535 parameters per statement; a larger page reads in several.
    internal const int ParameterBudget = 32_767;

    private readonly SelectedWrite[] required;

    internal ProjectionWrites(DbContext database)
    {
        database.ChangeTracker.DetectChanges();
        required = database
            .ChangeTracker.Entries()
            .Where(entry =>
                entry.State is EntityState.Added or EntityState.Modified or EntityState.Deleted
            )
            .Select(Capture)
            .ToArray();
    }

    internal async Task RequireStoredAsync(DbContext database, CancellationToken token)
    {
        database.ChangeTracker.DetectChanges();
        if (database.ChangeTracker.HasChanges())
            throw new InvalidOperationException(
                "The owned accepting projection save left unsaved changes."
            );

        if (
            required.Any(item =>
                item.State != EntityState.Deleted && item.Entry.State != EntityState.Unchanged
            )
        )
            throw new InvalidOperationException(
                "A selected projection write was detached or suppressed."
            );

        // A deletion is identified by its selected key; a write by every value it selected, or
        // the value the store generated and EF read back during save.
        var expected = required
            .Select(item =>
                item.Values.Where(value =>
                        item.State != EntityState.Deleted || value.Property.IsPrimaryKey()
                    )
                    .Select(value =>
                        (
                            value.Property,
                            Value: value.Generated
                                ? item.Entry.CurrentValues[value.Property]
                                : value.Value
                        )
                    )
                    .ToArray()
            )
            .ToArray();
        var present = new bool[required.Length];
        var matched = new bool[required.Length];
        for (int start = 0, end; start < required.Length; start = end)
        {
            int parameters = expected[start].Length;
            for (end = start + 1; end < required.Length; end++)
            {
                if (parameters + expected[end].Length > ParameterBudget)
                    break;

                parameters += expected[end].Length;
            }

            await ReadAsync(database, start, end, expected, present, matched, token);
        }

        for (int item = 0; item < required.Length; item++)
        {
            if (required[item].State == EntityState.Deleted)
            {
                if (present[item])
                    throw new InvalidOperationException(
                        "A selected projection deletion was not stored."
                    );

                continue;
            }

            if (!present[item])
                throw new InvalidOperationException("A selected projection row was not stored.");

            if (!matched[item])
                throw new InvalidOperationException(
                    "Selected projection values differ from the native stored row."
                );
        }
    }

    // One statement reads the evidence for a range of selected rows. Each expected value is bound as
    // the save binds it (Npgsql sends timestamps at microsecond precision), and the server casts it
    // to its mapped column type, which applies that type's modifier, such as a numeric scale.
    // Comparing JSON forms then matches numbers by value, JSON by content, and strings and other
    // values exactly, whatever the column's collation. A key matching more than one row fails.
    private async Task ReadAsync(
        DbContext database,
        int start,
        int end,
        (IProperty Property, object? Value)[][] expected,
        bool[] present,
        bool[] matched,
        CancellationToken token
    )
    {
        var sql = database.GetService<ISqlGenerationHelper>();
        await using var command = FeedStorage.Command(database, "");
        var text = new StringBuilder();
        foreach (
            var group in Enumerable
                .Range(start, end - start)
                .GroupBy(item =>
                    (required[item].Entry.Metadata, required[item].State == EntityState.Deleted)
                )
        )
        {
            var (type, deleted) = group.Key;
            var table = StoreObjectIdentifier.Table(type.GetTableName()!, type.GetSchema());
            var properties = expected[group.First()].Select(value => value.Property).ToArray();
            var keys = new List<string>();
            var values = new List<string>();
            for (int column = 0; column < properties.Length; column++)
            {
                var property = properties[column];
                string stored = "t." + sql.DelimitIdentifier(property.GetColumnName(table)!);
                string selected =
                    $"CAST(v.c{column.ToString(CultureInfo.InvariantCulture)} AS {property.GetColumnType(table)})";
                if (property.IsPrimaryKey())
                    keys.Add($"{stored} = {selected}");

                values.Add(
                    $"pg_catalog.to_jsonb({stored}) IS NOT DISTINCT FROM pg_catalog.to_jsonb({selected})"
                );
            }

            if (text.Length > 0)
                text.Append(" UNION ALL ");

            text.Append(
                "SELECT v.item, s.found > 0, coalesce(s.found = 1 AND s.matched, false) FROM (VALUES "
            );
            bool first = true;
            foreach (int item in group)
            {
                text.Append(first ? "(" : ", (")
                    .Append(item.ToString(CultureInfo.InvariantCulture));
                first = false;
                foreach (var (property, value) in expected[item])
                {
                    string name =
                        "p" + command.Parameters.Count.ToString(CultureInfo.InvariantCulture);
                    command.Parameters.Add(
                        (
                            property.FindRelationalTypeMapping(table)
                            ?? property.GetRelationalTypeMapping()
                        ).CreateParameter(command, name, value, property.IsNullable)
                    );
                    text.Append(", @").Append(name);
                }

                text.Append(')');
            }

            text.Append(") AS v(item");
            for (int column = 0; column < properties.Length; column++)
                text.Append(", c").Append(column.ToString(CultureInfo.InvariantCulture));

            // The key lookup follows the column's own equality; the comparison is exact.
            text.Append(
                CultureInfo.InvariantCulture,
                $") CROSS JOIN LATERAL (SELECT count(*) AS found, bool_and({(deleted ? "true" : string.Join(" AND ", values))}) AS matched FROM {sql.DelimitIdentifier(table.Name, table.Schema)} t WHERE {string.Join(" AND ", keys)}) AS s"
            );
        }

        command.CommandText = text.ToString();
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
        {
            int item = reader.GetInt32(0);
            present[item] = reader.GetBoolean(1);
            matched[item] = reader.GetBoolean(2);
        }
    }

    private static SelectedWrite Capture(EntityEntry entry)
    {
        if (
            entry.Metadata.IsOwned()
            || entry.Metadata.BaseType is not null
            || entry.Metadata.GetDerivedTypes().Any()
            || entry.Metadata.GetComplexProperties().Any()
            || entry.Metadata.GetTableName() is null
            || entry.Metadata.GetViewName() is not null
            || entry.Metadata.GetSqlQuery() is not null
            || entry.Metadata.GetFunctionName() is not null
            || entry.Metadata.GetMappingFragments(StoreObjectType.Table).Any()
            || entry
                .Context.Model.GetEntityTypes()
                .Count(type =>
                    type.GetTableName() == entry.Metadata.GetTableName()
                    && type.GetSchema() == entry.Metadata.GetSchema()
                ) != 1
        )
            throw new InvalidOperationException(
                "Projection output requires ordinary single-table scalar entities without owned, complex, inherited or split mappings."
            );

        var values = entry
            .CurrentValues.Properties.Select(property =>
            {
                object? value = entry.CurrentValues[property];
                Type type = Nullable.GetUnderlyingType(property.ClrType) ?? property.ClrType;
                if (
                    !(
                        type.IsPrimitive
                        || type.IsEnum
                        || type == typeof(string)
                        || type == typeof(byte[])
                        || type == typeof(decimal)
                        || type == typeof(Guid)
                        || type == typeof(DateTime)
                        || type == typeof(DateTimeOffset)
                        || type == typeof(DateOnly)
                        || type == typeof(TimeOnly)
                        || type == typeof(TimeSpan)
                        || type == typeof(JsonElement)
                    )
                )
                    throw new InvalidOperationException(
                        "Projection output supports native scalar CLR values, strings, bytea and JsonElement; custom objects and other arrays require a separately proved adapter."
                    );

                if (
                    property.ValueGenerated
                    is not (
                        ValueGenerated.Never
                        or ValueGenerated.OnAdd
                        or ValueGenerated.OnUpdate
                        or ValueGenerated.OnAddOrUpdate
                    )
                )
                    throw new InvalidOperationException(
                        "This projection value-generation mode is unsupported."
                    );

                object? snapshot = value switch
                {
                    byte[] bytes => bytes.ToArray(),
                    JsonElement json => json.Clone(),
                    _ => value,
                };
                var member = entry.Property(property.Name);
                bool generated =
                    entry.State == EntityState.Added
                        && property.ValueGenerated
                            is ValueGenerated.OnAdd
                                or ValueGenerated.OnAddOrUpdate
                        && (
                            member.IsTemporary
                            || property.GetBeforeSaveBehavior() == PropertySaveBehavior.Ignore
                            || property.GetValueComparer().Equals(value, property.Sentinel)
                        )
                    || entry.State == EntityState.Modified
                        && property.ValueGenerated
                            is ValueGenerated.OnUpdate
                                or ValueGenerated.OnAddOrUpdate
                        && (
                            property.GetAfterSaveBehavior() == PropertySaveBehavior.Ignore
                            || !member.IsModified
                        );
                return new SelectedValue(property, snapshot, generated);
            })
            .ToArray();

        return new(entry, entry.State, values);
    }

    private sealed record SelectedWrite(
        EntityEntry Entry,
        EntityState State,
        SelectedValue[] Values
    );

    private sealed record SelectedValue(IProperty Property, object? Value, bool Generated);
}
