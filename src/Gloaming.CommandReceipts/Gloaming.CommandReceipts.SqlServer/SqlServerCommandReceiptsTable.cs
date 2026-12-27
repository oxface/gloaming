using Gloaming.StorageVerification.SqlServer.StorageAuthoring;
using Gloaming.StorageVerification.StorageAuthoring;

namespace Gloaming.CommandReceipts.SqlServer;

// The constraint names of the DDL text, and the verification of a receipt table against this
// version's text.
internal static class SqlServerCommandReceiptsTable
{
    private const string Expected = "#gloaming_expected_table";
    internal const int MaxIdentifierLength = 128;

    // SQL Server keeps constraint names unique in a schema, so each holds the table's.
    // Gloaming.CommandReceipts.EntityFrameworkCore.SqlServer has the same rule. The table's name is
    // cut where the whole would be too long, and never inside a character of two code units. A
    // temporary table's constraints stay unnamed: a contained database refuses the names, and in
    // tempdb those of two sessions would meet.
    internal static string Constraint(string start, string table, string end = "")
    {
        if (table.StartsWith('#'))
            return "";

        int length = Math.Min(table.Length, MaxIdentifierLength - start.Length - end.Length);
        if (length < table.Length && char.IsHighSurrogate(table[length - 1]))
            length--;

        string name = start + table[..length] + end;
        return $"CONSTRAINT [{name.Replace("]", "]]", StringComparison.Ordinal)}] ";
    }

    internal static IStorageVerification Verification(string schema, string table) =>
        new SqlServerTableVerification(
            "command-receipt",
            schema,
            table,
            new SqlServerCommandReceipts(
                SqlServerTableVerification.ExpectedSchema,
                Expected
            ).CreateTableSql(),
            Expected
        );
}
