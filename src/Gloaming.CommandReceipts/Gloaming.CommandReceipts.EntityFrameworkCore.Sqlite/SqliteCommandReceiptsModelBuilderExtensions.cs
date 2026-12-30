using Gloaming.EntityFrameworkCore.Sqlite;
using Gloaming.EntityFrameworkCore.Sqlite.CapabilityAuthoring;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Gloaming.CommandReceipts.EntityFrameworkCore.Sqlite;

/// <summary>Adds the SQLite command receipts table to an EF model, so that the application's
/// migrations create and alter it.</summary>
/// <remarks>
/// <para>
/// The mapping is for migrations only. It has no row class and no <c>DbSet</c>, and Gloaming keeps
/// writing the rows with SQL on the caller's transaction. It describes the table that
/// <c>SqliteCommandReceipts.CreateTableSql()</c> of <c>Gloaming.CommandReceipts.Sqlite</c> returns
/// as DDL text, down to the names of its checks. EF writes no <c>STRICT</c> of its own, so the
/// context's options need
/// <see cref="SqliteStrictTablesDbContextOptionsBuilderExtensions.UseSqliteStrictTables(DbContextOptionsBuilder)"/>,
/// and the mapping throws without it.
/// </para>
/// <para>
/// To add another setting to the table, take its entity from the model by name, as in
/// <c>model.Entity("Gloaming.CommandReceipt:main.command_receipts")</c>. A property is named like
/// its column, in PascalCase, as in <c>ScopeKey</c> for <c>scope_key</c>, and keeps that name
/// when a later version renames the column.
/// </para>
/// </remarks>
public static class SqliteCommandReceiptsModelBuilderExtensions
{
    // The consumer's migration snapshot stores the entity name and each property name. When a column
    // is renamed, change the column name and keep the property name: EF then renames the column.
    // With a new property name EF pairs the column with any new one of its type, or drops it with its
    // data and adds another.

    private const string Text = "TEXT";

    /// <summary>Maps one command receipts table.</summary>
    /// <remarks>Its entity is named <c>Gloaming.CommandReceipt:main.table</c>.</remarks>
    /// <param name="model">The model of the context whose migrations own the table.</param>
    /// <param name="schema">The table's schema, as passed to the store, which must be
    /// <c>main</c>.</param>
    /// <param name="table">The table's name, as passed to the store.</param>
    /// <returns>The same model builder.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="model"/>, <paramref name="schema"/> or <paramref name="table"/> is null.
    /// </exception>
    /// <exception cref="ArgumentException">The schema is not <c>main</c>, or the table's name is
    /// blank, contains NUL or starts with <c>sqlite_</c>.</exception>
    /// <exception cref="InvalidOperationException">The options of the context do not have
    /// <c>UseSqliteStrictTables</c>.</exception>
    public static ModelBuilder ConfigureSqliteCommandReceiptTable(
        this ModelBuilder model,
        string schema,
        string table = "command_receipts"
    )
    {
        ArgumentNullException.ThrowIfNull(model);
        ValidateNames(schema, table);

        var row = model.SharedTypeEntity<Dictionary<string, object>>(
            $"Gloaming.CommandReceipt:main.{table}"
        );
        // The checks and the default in the words of the DDL text.
        row.ToTable(table, mapped =>
        {
            mapped.HasCheckConstraint("ck_command_receipt_format_version", "format_version > 0");
            mapped.HasCheckConstraint(
                "ck_command_receipt_id_format",
                "operation_id GLOB replace('hhhhhhhh-hhhh-hhhh-hhhh-hhhhhhhhhhhh', 'h', '[0-9a-f]')"
            );
        });
        Column<string>(row, "ScopeKey", "scope_key", Text);
        Column<string>(row, "Operation", "operation", Text);
        Column<string>(row, "OperationId", "operation_id", Text);
        Column<int>(row, "FormatVersion", "format_version", "INTEGER");
        Column<string>(row, "Input", "input", Text);
        Column<string>(row, "Result", "result", Text);
        Column<long>(row, "RetainedAt", "retained_at", "INTEGER")
            .HasDefaultValueSql(
                "CAST(ROUND((julianday('now') - 2440587.5) * 86400000.0) AS INTEGER)"
            );
        row.HasKey("ScopeKey", "Operation", "OperationId");
        row.HasSqliteStrictTable();
        return model;
    }

    // A collation that the consumer's context gives every property of a type is taken off again. The
    // column type does not override it, and a later change of it would rebuild the table. A converter
    // changes nothing in the table, because the column type is given.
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
            .UseCollation(null);

    private static void ValidateNames(string schema, string table)
    {
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(table);

        // EF's SQLite provider leaves a schema out of its SQL, so the table would silently be in
        // main.
        if (!schema.Equals("main", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException(
                "Use the schema main: EF migrations create SQLite tables in no other database.",
                nameof(schema)
            );
        if (string.IsNullOrWhiteSpace(table) || table.Contains('\0', StringComparison.Ordinal))
            throw new ArgumentException(
                "Use a nonblank SQLite identifier with no NUL character.",
                nameof(table)
            );
        if (table.StartsWith("sqlite_", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException(
                "Use a table name that does not start with sqlite_, which SQLite reserves.",
                nameof(table)
            );
    }
}
