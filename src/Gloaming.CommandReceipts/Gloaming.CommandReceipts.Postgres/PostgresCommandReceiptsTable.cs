using Gloaming.StorageVerification.Postgres.StorageAuthoring;
using Gloaming.StorageVerification.StorageAuthoring;

namespace Gloaming.CommandReceipts.Postgres;

// The verification of a receipt table against this version's DDL text.
internal static class PostgresCommandReceiptsTable
{
    private const string Expected = "gloaming_expected_table";

    internal static IStorageVerification Verification(string schema, string table) =>
        new PostgresTableVerification(
            "command-receipt",
            schema,
            table,
            new PostgresCommandReceipts(
                PostgresTableVerification.ExpectedSchema,
                Expected
            ).CreateTableSql(),
            Expected
        );
}
