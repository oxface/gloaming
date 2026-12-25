using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Gloaming.Messaging.EntityFrameworkCore.Sqlite;

// One table in the consumer's model, as an entity without a row class. Its indexes have the names
// of the DDL text, so that a later migration finds them in a table that was created from the text.
// EF changes a key or a check by rebuilding the table, which needs no name.
internal sealed class MappedTable
{
    private readonly StorageTable _table;
    private readonly EntityTypeBuilder<Dictionary<string, object>> _row;

    // The consumer's snapshot stores the entity name, so a kind never changes either.
    internal MappedTable(ModelBuilder model, string kind, StorageTable table)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(table);
        // EF's SQLite provider leaves a schema out of its SQL, so the table would silently be in
        // main.
        if (!table.Schema.Equals("main", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException(
                "Use the schema main: EF migrations create SQLite tables in no other database.",
                nameof(table)
            );
        if (table.Name.StartsWith("sqlite_", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException(
                "Use a table name that does not start with sqlite_, which SQLite reserves.",
                nameof(table)
            );
        StrictTablesCall.Require(model);

        _table = table;
        _row = model.SharedTypeEntity<Dictionary<string, object>>(
            $"Gloaming.{kind}:main.{table.Name}"
        );
        _row.ToTable(table.Name);
        _row.HasAnnotation(StrictTablesSqlGenerator.StrictAnnotation, true);
    }

    internal PropertyBuilder<T> Required<T>(string property, string column, string type) =>
        Optional<T>(property, column, type).IsRequired();

    // What the consumer's context gives every property of a type is taken off again: a converter
    // and a collation. The column type does not override them, and a later change of them would
    // rebuild the table. Lengths and precisions have no effect on SQLite's types.
    internal PropertyBuilder<T> Optional<T>(string property, string column, string type) =>
        _row.IndexerProperty<T>(property)
            .HasColumnName(column)
            .HasColumnType(type)
            .HasConversion((ValueConverter?)null)
            .UseCollation(null);

    internal void Key(params string[] properties) => _row.HasKey(properties);

    internal void Unique(params string[] properties) => _row.HasAlternateKey(properties);

    internal void Check(string name, string sql) =>
        _row.ToTable(table => table.HasCheckConstraint(name, sql));

    internal void Index(string suffix, string filter, params string[] properties) =>
        _row.HasIndex(properties).HasDatabaseName($"{_table.Name}_{suffix}").HasFilter(filter);

    internal void References(MappedTable principal, params string[] properties) =>
        _row.HasOne(principal._row.Metadata.Name, null)
            .WithMany()
            .HasForeignKey(properties)
            .OnDelete(DeleteBehavior.NoAction);
}
