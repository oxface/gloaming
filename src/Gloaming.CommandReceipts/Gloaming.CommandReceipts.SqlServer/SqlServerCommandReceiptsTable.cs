using Gloaming.StorageVerification.SqlServer.StorageAuthoring;
using Gloaming.StorageVerification.StorageAuthoring;

namespace Gloaming.CommandReceipts.SqlServer;

// The verification of a receipt table against this version's DDL text.
internal static class SqlServerCommandReceiptsTable
{
    private const string Expected = "#gloaming_expected_table";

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
