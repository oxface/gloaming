using Gloaming.StorageVerification.Sqlite.StorageAuthoring;
using Gloaming.StorageVerification.StorageAuthoring;

namespace Gloaming.CommandReceipts.Sqlite;

// The verification of a receipt table against this version's DDL text.
internal static class SqliteCommandReceiptsTable
{
    private const string Expected = "gloaming_expected_table";

    internal static IStorageVerification Verification(string schema, string table) =>
        new SqliteTableVerification(
            "command-receipt",
            schema,
            table,
            new SqliteCommandReceipts(
                SqliteTableVerification.ExpectedSchema,
                Expected
            ).CreateTableSql(),
            Expected
        );
}
