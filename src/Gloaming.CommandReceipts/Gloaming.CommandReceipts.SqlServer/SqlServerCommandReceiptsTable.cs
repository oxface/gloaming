using Gloaming.AdoNet.SqlServer.StorageAuthoring;
using Gloaming.StorageVerification.SqlServer.StorageAuthoring;
using Gloaming.StorageVerification.StorageAuthoring;

namespace Gloaming.CommandReceipts.SqlServer;

// The constraint names of the DDL text, and the verification of a receipt table against this
// version's text.
internal static class SqlServerCommandReceiptsTable
{
    private const string Expected = "#gloaming_expected_table";

    // The clause that names a constraint in the DDL text, or nothing for a temporary table: a
    // contained database refuses the names, and in tempdb those of two sessions would meet. The name
    // is quoted here, where it enters the text, whatever the rule that builds it leaves in it.
    internal static string Constraint(string start, string table, string end = "")
    {
        if (table.StartsWith('#'))
            return "";

        string name = SqlServerConstraintName.Of(start, table, end);
        return $"CONSTRAINT {SqlServerCommandReceipts.Quote(name)} ";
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
