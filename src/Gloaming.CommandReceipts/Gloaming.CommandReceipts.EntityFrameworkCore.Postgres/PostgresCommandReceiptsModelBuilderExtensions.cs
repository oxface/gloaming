using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Gloaming.CommandReceipts.EntityFrameworkCore.Postgres;

/// <summary>Adds the PostgreSQL command receipts table to an EF model, so that the application's
/// migrations create and alter it.</summary>
/// <remarks>
/// <para>
/// The mapping is for migrations only. It has no row class and no <c>DbSet</c>, and Gloaming keeps
/// writing the rows with SQL on the caller's transaction. It describes the table that
/// <c>PostgresCommandReceipts.CreateTableSql()</c> of <c>Gloaming.CommandReceipts.Postgres</c>
/// returns as DDL text, down to the names of its key and check.
/// </para>
/// <para>
/// To add a row security policy or another setting to the table, take its entity from the model by
/// name, as in <c>model.Entity("Gloaming.CommandReceipt:app.command_receipts")</c>. A property is
/// named like its column, in PascalCase, as in <c>ScopeKey</c> for <c>scope_key</c>, and keeps that
/// name when a later version renames the column.
/// </para>
/// </remarks>
public static class PostgresCommandReceiptsModelBuilderExtensions
{
    // The consumer's migration snapshot stores the entity name and each property name. When a column
    // is renamed, change the column name and keep the property name: EF then renames the column.
    // With a new property name EF pairs the column with any new one of its type, or drops it with its
    // data and adds another.

    private const int MaxIdentifierBytes = 63;

    /// <summary>Maps one command receipts table.</summary>
    /// <remarks>Its entity is named <c>Gloaming.CommandReceipt:schema.table</c>.</remarks>
    /// <param name="model">The model of the context whose migrations own the table.</param>
    /// <param name="schema">The table's schema, as passed to the store.</param>
    /// <param name="table">The table's name, as passed to the store.</param>
    /// <returns>The same model builder.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="model"/>, <paramref name="schema"/> or <paramref name="table"/> is null.
    /// </exception>
    /// <exception cref="ArgumentException">A name is blank, contains NUL or is longer than 63 UTF-8
    /// bytes.</exception>
    public static ModelBuilder ConfigurePostgresCommandReceiptTable(
        this ModelBuilder model,
        string schema,
        string table = "command_receipts"
    )
    {
        ArgumentNullException.ThrowIfNull(model);
        ValidateIdentifier(schema, nameof(schema));
        ValidateIdentifier(table, nameof(table));

        var row = model.SharedTypeEntity<Dictionary<string, object>>(
            $"Gloaming.CommandReceipt:{schema}.{table}"
        );
        row.ToTable(table, schema, mapped =>
            mapped.HasCheckConstraint(
                ConstraintName(table, "_format_version_check"),
                "format_version > 0"
            )
        );
        Column<string>(row, "ScopeKey", "scope_key", "character varying(256)").UseCollation("C");
        Column<string>(row, "Operation", "operation", "character varying(128)").UseCollation("C");
        Column<Guid>(row, "OperationId", "operation_id", "uuid");
        Column<int>(row, "FormatVersion", "format_version", "integer");
        Column<string>(row, "Input", "input", "text");
        Column<string>(row, "Result", "result", "text");
        row.HasKey("ScopeKey", "Operation", "OperationId").HasName(ConstraintName(table, "_pkey"));
        return model;
    }

    // What the consumer's context gives every property of a type is taken off again: a converter and
    // a collation. The column type does not override them.
    private static PropertyBuilder<T> Column<T>(
        EntityTypeBuilder<Dictionary<string, object>> row,
        string property,
        string column,
        string type
    ) =>
        row.IndexerProperty<T>(property)
            .IsRequired()
            .HasColumnName(column)
            .HasColumnType(type)
            .HasConversion((ValueConverter?)null)
            .UseCollation(null);

    // The name that PostgreSQL gives a constraint that the DDL text leaves unnamed, so that a later
    // migration finds it in a table that was created from the text. PostgreSQL cuts the table's name
    // where the whole would be too long, and splits no character.
    private static string ConstraintName(string table, string end)
    {
        byte[] name = Encoding.UTF8.GetBytes(table);
        int length = Math.Min(name.Length, MaxIdentifierBytes - end.Length);
        while (length < name.Length && (name[length] & 0xC0) == 0x80)
            length--;

        return Encoding.UTF8.GetString(name, 0, length) + end;
    }

    // The store's rule: PostgreSQL would cut a longer name.
    private static void ValidateIdentifier(string identifier, string paramName)
    {
        ArgumentNullException.ThrowIfNull(identifier, paramName);

        if (
            string.IsNullOrWhiteSpace(identifier)
            || identifier.Contains('\0', StringComparison.Ordinal)
            || Encoding.UTF8.GetByteCount(identifier) > MaxIdentifierBytes
        )
            throw new ArgumentException(
                "Use a nonblank PostgreSQL identifier of at most 63 UTF-8 bytes with no NUL character.",
                paramName
            );
    }
}
