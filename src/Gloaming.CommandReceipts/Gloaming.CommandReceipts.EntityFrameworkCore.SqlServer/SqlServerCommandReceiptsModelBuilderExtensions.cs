using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Gloaming.CommandReceipts.EntityFrameworkCore.SqlServer;

/// <summary>Adds the SQL Server command receipts table to an EF model, so that the application's
/// migrations create and alter it.</summary>
/// <remarks>
/// <para>
/// The mapping is for migrations only. It has no row class and no <c>DbSet</c>, and Gloaming keeps
/// writing the rows with SQL on the caller's transaction. It describes the table that
/// <c>SqlServerCommandReceipts.CreateTableSql()</c> of <c>Gloaming.CommandReceipts.SqlServer</c>
/// returns as DDL text, down to the names of its key and check.
/// </para>
/// <para>
/// To add another setting to the table, take its entity from the model by name, as in
/// <c>model.Entity("Gloaming.CommandReceipt:app.command_receipts")</c>. A property is named like
/// its
/// column, in PascalCase, as in <c>ScopeKey</c> for <c>scope_key</c>, and keeps that name when a
/// later version renames the column.
/// </para>
/// </remarks>
public static class SqlServerCommandReceiptsModelBuilderExtensions
{
    // The consumer's migration snapshot stores the entity name and each property name. When a column
    // is renamed, change the column name and keep the property name: EF then renames the column.
    // With a new property name EF pairs the column with any new one of its type, or drops it with its
    // data and adds another.

    private const int MaxIdentifierLength = 128;
    private const string KeyCollation = "Latin1_General_100_BIN2";

    /// <summary>Maps one command receipts table.</summary>
    /// <remarks>Its entity is named <c>Gloaming.CommandReceipt:schema.table</c>.</remarks>
    /// <param name="model">The model of the context whose migrations own the table.</param>
    /// <param name="schema">The table's schema, as passed to the store.</param>
    /// <param name="table">The table's name, as passed to the store.</param>
    /// <returns>The same model builder.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="model"/>, <paramref name="schema"/> or <paramref name="table"/> is null.
    /// </exception>
    /// <exception cref="ArgumentException">A name is blank, contains NUL or is longer than 128
    /// characters.</exception>
    public static ModelBuilder ConfigureSqlServerCommandReceiptTable(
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
                ConstraintName("ck_", table, "_format_version"),
                "format_version > 0"
            )
        );
        Column<string>(row, "ScopeKey", "scope_key", "nvarchar(256)").UseCollation(KeyCollation);
        Column<string>(row, "Operation", "operation", "nvarchar(128)").UseCollation(KeyCollation);
        Column<Guid>(row, "OperationId", "operation_id", "uniqueidentifier");
        Column<int>(row, "FormatVersion", "format_version", "int");
        Column<string>(row, "Input", "input", "nvarchar(max)");
        Column<string>(row, "Result", "result", "nvarchar(max)");
        row.HasKey("ScopeKey", "Operation", "OperationId").HasName(ConstraintName("pk_", table));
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

    // The DDL text's rule, so that a later migration finds the constraint in a table that was created
    // from the text. The table's name is cut where the whole would be too long, and never inside a
    // character of two code units.
    private static string ConstraintName(string start, string table, string end = "")
    {
        int length = Math.Min(table.Length, MaxIdentifierLength - start.Length - end.Length);
        if (length < table.Length && char.IsHighSurrogate(table[length - 1]))
            length--;

        return start + table[..length] + end;
    }

    // The store's rule.
    private static void ValidateIdentifier(string identifier, string paramName)
    {
        ArgumentNullException.ThrowIfNull(identifier, paramName);

        if (
            string.IsNullOrWhiteSpace(identifier)
            || identifier.Contains('\0', StringComparison.Ordinal)
            || identifier.Length > MaxIdentifierLength
        )
            throw new ArgumentException(
                "Use a nonblank SQL Server identifier of at most 128 characters with no NUL character.",
                paramName
            );
    }
}
