using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Gloaming.Messaging.EntityFrameworkCore.SqlServer;

// One table in the consumer's model, as an entity without a row class. Keys, checks, defaults and
// indexes have the names that the DDL text gives them, so that a later migration finds them in a
// table that was created from the text. IsClustered and IncludeProperties are all that this package
// uses of the SQL Server provider; EF's relational API has the rest.
internal sealed class MappedTable
{
    private const int MaximumIdentifierLength = 128;

    private readonly StorageTable _table;
    private readonly EntityTypeBuilder<Dictionary<string, object>> _row;

    // The consumer's snapshot stores the entity name, so a kind never changes either.
    internal MappedTable(ModelBuilder model, string kind, StorageTable table)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(table);
        Identifier(table.Schema, nameof(table));
        Identifier(table.Name, nameof(table));

        _table = table;
        _row = model.SharedTypeEntity<Dictionary<string, object>>(
            $"Gloaming.{kind}:{table.Schema}.{table.Name}"
        );
        _row.ToTable(table.Name, table.Schema);
    }

    // A zero is SQL here too: EF writes the value 0L as CAST(0 AS bigint), which is another default
    // than the text's.
    internal PropertyBuilder<T> Required<T>(
        string property,
        string column,
        string type,
        string? defaultSql = null
    )
    {
        var mapped = Optional<T>(property, column, type).IsRequired();
        if (defaultSql is not null)
            mapped
                .HasDefaultValueSql(defaultSql)
                .Metadata.SetDefaultConstraintName(ConstraintName("df_", $"_{column}"));

        return mapped;
    }

    // What the consumer's context gives every property of a type is taken off again: a converter
    // and a collation. A precision or length needs no reset, because the column type states its
    // own.
    internal PropertyBuilder<T> Optional<T>(string property, string column, string type) =>
        _row.IndexerProperty<T>(property)
            .HasColumnName(column)
            .HasColumnType(type)
            .HasConversion((ValueConverter?)null)
            .UseCollation(null);

    internal KeyBuilder Key(params string[] properties) =>
        _row.HasKey(properties).HasName(ConstraintName("pk_"));

    internal void NonclusteredKey(params string[] properties) => Key(properties).IsClustered(false);

    internal void Check(string subject, string sql) =>
        _row.ToTable(table => table.HasCheckConstraint(ConstraintName("ck_", $"_{subject}"), sql));

    internal void Index(string name, string[] properties, string filter, string[]? included = null)
    {
        var index = _row.HasIndex(properties).HasDatabaseName(name).HasFilter(filter);
        if (included is not null)
            index.IncludeProperties(included);
    }

    internal void UniqueClusteredIndex(string name, string[] properties) =>
        _row.HasIndex(properties).HasDatabaseName(name).IsUnique().IsClustered();

    // SQL Server would refuse a longer name, and so do the stores.
    private static void Identifier(string identifier, string paramName)
    {
        if (identifier.Length > MaximumIdentifierLength)
            throw new ArgumentException(
                "Use SQL Server identifiers of at most 128 characters.",
                paramName
            );
    }

    // The DDL text's rule. A ] is left out, because EF doesn't double it in the name of a default.
    // The table's name is cut where the whole would be too long, and never inside a character of
    // two code units.
    private string ConstraintName(string start, string end = "")
    {
        string table = _table.Name.Replace("]", "", StringComparison.Ordinal);
        int length = Math.Min(table.Length, MaximumIdentifierLength - start.Length - end.Length);
        if (length < table.Length && char.IsHighSurrogate(table[length - 1]))
            length--;

        return start + table[..length] + end;
    }
}
