using Gloaming.AdoNet.SqlServer.StorageAuthoring;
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
    private readonly StorageTable _table;
    private readonly EntityTypeBuilder<Dictionary<string, object>> _row;

    // The consumer's snapshot stores the entity name, so a kind never changes either.
    internal MappedTable(ModelBuilder model, string kind, StorageTable table)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(table);
        SqlServerIdentifier.Require(table.Schema, nameof(table));
        SqlServerIdentifier.Require(table.Name, nameof(table));
        // Such a table is temporary: a migration would report success and leave no table.
        if (table.Name.StartsWith('#'))
            throw new ArgumentException(
                "Use a table name that does not start with #, which names a temporary table.",
                nameof(table)
            );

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
                .Metadata.SetDefaultConstraintName(
                    SqlServerConstraintName.Of("df_", _table.Name, $"_{column}")
                );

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
        _row.HasKey(properties).HasName(SqlServerConstraintName.Of("pk_", _table.Name));

    internal void NonclusteredKey(params string[] properties) => Key(properties).IsClustered(false);

    internal void Check(string subject, string sql) =>
        _row.ToTable(table =>
            table.HasCheckConstraint(
                SqlServerConstraintName.Of("ck_", _table.Name, $"_{subject}"),
                sql
            )
        );

    internal void Index(string name, string[] properties, string filter, string[]? included = null)
    {
        var index = _row.HasIndex(properties).HasDatabaseName(name).HasFilter(filter);
        if (included is not null)
            index.IncludeProperties(included);
    }

    // Without the filter that EF gives a unique index with a nullable column.
    internal void UniqueIndex(string name, params string[] properties) =>
        _row.HasIndex(properties).HasDatabaseName(name).IsUnique().HasFilter(null);

    internal void ClusteredIndex(string name, params string[] properties) =>
        _row.HasIndex(properties).HasDatabaseName(name).IsClustered();

    // The principal's columns are its primary key.
    internal void References(string subject, MappedTable principal, params string[] properties) =>
        _row.HasOne(principal._row.Metadata.Name, null)
            .WithMany()
            .HasForeignKey(properties)
            .OnDelete(DeleteBehavior.NoAction)
            .HasConstraintName(SqlServerConstraintName.Of("fk_", _table.Name, $"_{subject}"));

    internal void UniqueClusteredIndex(string name, string[] properties) =>
        _row.HasIndex(properties).HasDatabaseName(name).IsUnique().IsClustered();
}
