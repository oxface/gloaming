using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Gloaming.Messaging.EntityFrameworkCore.Postgres;

// One table in the consumer's model, as an entity without a row class. Keys and indexes that the
// DDL text leaves unnamed get the names that PostgreSQL gives them there, so that a later migration
// finds them in a table that was created from the text.
internal sealed class MappedTable
{
    private const int MaxIdentifierBytes = 63;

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

    internal PropertyBuilder<T> Required<T>(string property, string column, string type) =>
        Optional<T>(property, column, type).IsRequired();

    // What the consumer's context gives every property of a type is taken off again: a converter, a
    // collation and a precision. The column type does not override them.
    internal PropertyBuilder<T> Optional<T>(string property, string column, string type)
    {
        var mapped = _row.IndexerProperty<T>(property)
            .HasColumnName(column)
            .HasColumnType(type)
            .HasConversion((ValueConverter?)null)
            .UseCollation(null);
        mapped.Metadata.SetPrecision(null);
        return mapped;
    }

    internal void Key(params string[] properties) =>
        _row.HasKey(properties).HasName(DefaultName("", "pkey"));

    internal void Check(string name, string sql) =>
        _row.ToTable(table => table.HasCheckConstraint(name, sql));

    internal IndexBuilder Index(params string[] properties)
    {
        var index = _row.HasIndex(properties);
        string columns = Columns(properties);
        string name = DefaultName(columns, "idx");
        // PostgreSQL numbers a name that the shortening made equal to that of another index of this
        // table.
        for (int number = 1; IsTaken(name, index); number++)
            name = DefaultName(columns, $"idx{number}");

        return index.HasDatabaseName(name);
    }

    internal void References(MappedTable principal, params string[] properties) =>
        _row.HasOne(principal._row.Metadata.Name, null)
            .WithMany()
            .HasForeignKey(properties)
            .OnDelete(DeleteBehavior.NoAction)
            .HasConstraintName(DefaultName(Columns(properties), "fkey"));

    private string Columns(string[] properties) =>
        string.Join('_', properties.Select(name => _row.Property(name).Metadata.GetColumnName()));

    private bool IsTaken(string name, IndexBuilder index) =>
        _row
            .Metadata.GetIndexes()
            .Any(other => other != index.Metadata && other.GetDatabaseName() == name);

    // PostgreSQL would cut a longer name, and the stores refuse it.
    private static void Identifier(string identifier, string paramName)
    {
        if (Encoding.UTF8.GetByteCount(identifier) > MaxIdentifierBytes)
            throw new ArgumentException(
                "Use PostgreSQL identifiers of at most 63 UTF-8 bytes.",
                paramName
            );
    }

    // PostgreSQL's rule: the longer of the table's name and the column names loses bytes until the
    // whole fits, and no character is split.
    private string DefaultName(string columns, string label)
    {
        byte[] table = Encoding.UTF8.GetBytes(_table.Name);
        string separator = columns.Length > 0 ? "_" : "";
        int available = MaxIdentifierBytes - separator.Length - 1 - label.Length;
        int tableBytes = table.Length;
        int columnBytes = columns.Length;
        while (tableBytes + columnBytes > available)
        {
            if (tableBytes > columnBytes)
                tableBytes--;
            else
                columnBytes--;
        }

        while (tableBytes < table.Length && (table[tableBytes] & 0xC0) == 0x80)
            tableBytes--;

        string name = Encoding.UTF8.GetString(table, 0, tableBytes);
        return $"{name}{separator}{columns[..columnBytes]}_{label}";
    }
}
