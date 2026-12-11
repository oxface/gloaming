using Gloaming.Persistence.EntityFrameworkCore.Postgres;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Gloaming.Persistence.Postgres.Tests;

// The interceptor's setup and adoption-check SQL call pg_catalog.current_setting and
// pg_catalog.set_config, so functions of the same name earlier on the search path can't fake
// the tenant setting. Each shadow below lies in the direction that would weaken isolation.
public sealed class SearchPathTests(PostgreSqlFixture postgres) : IClassFixture<PostgreSqlFixture>
{
    private const string SettingSql = """
        SELECT NULLIF(pg_catalog.current_setting('consumer.partition_key', true), '') AS "Value"
        """;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // A set_config that reports success without setting anything, on the runtime role's
    // default search path: setup must still set the transaction or session value.
    [Theory]
    [InlineData(RlsScope.Transaction)]
    [InlineData(RlsScope.TransactionOrConnection)]
    public async Task SetupSetsTheTenantDespiteAShadowingSetConfig(RlsScope scope)
    {
        await using var proof = await JournalDatabase.CreateProofAsync(postgres, Token);
        await proof.AdminSqlAsync(
            $"""
            CREATE FUNCTION public.set_config(text, text, boolean) RETURNS text
                LANGUAGE sql AS 'SELECT $2';
            ALTER ROLE "{proof.Role}" SET search_path = public, pg_catalog;
            """,
            Token
        );
        await using var operation = new AdoptionOperation(proof, ProofDatabase.Alpha, scope);
        var notes = operation.Notes;
        await notes.Database.OpenConnectionAsync(Token);
        await using (
            var path = new NpgsqlCommand(
                "SELECT pg_catalog.current_setting('search_path')",
                (NpgsqlConnection)notes.Database.GetDbConnection()
            )
        )
            Assert.Equal("public, pg_catalog", await path.ExecuteScalarAsync(Token));

        await using (
            scope == RlsScope.TransactionOrConnection
                ? null
                : await notes.Database.BeginTransactionAsync(Token)
        )
        {
            Assert.Equal(
                ProofDatabase.Alpha,
                await notes.Database.SqlQueryRaw<string>(SettingSql).SingleAsync(Token)
            );
            Assert.Equal(
                ["Alpha"],
                await notes.Notes.IgnoreQueryFilters().Select(row => row.Body).ToArrayAsync(Token)
            );
        }
    }

    // A current_setting that reports the tenant for a cleared setting, first on this
    // transaction's search path: the adoption check must still read the cleared value.
    [Fact]
    public async Task TheAdoptionCheckReadsTheSettingDespiteAShadowingCurrentSetting()
    {
        await using var proof = await JournalDatabase.CreateProofAsync(postgres, Token);
        await proof.AdminSqlAsync(
            $"""
            CREATE FUNCTION public.current_setting(text, boolean) RETURNS text
                LANGUAGE sql AS $$
                SELECT COALESCE(
                    NULLIF(pg_catalog.current_setting($1, $2), ''),
                    {Literal(ProofDatabase.Alpha)}
                )
                $$;
            """,
            Token
        );
        await using var operation = new AdoptionOperation(proof, ProofDatabase.Alpha);
        var notes = operation.Notes;
        await using var transaction = await notes.Database.BeginTransactionAsync(Token);
        var native = (NpgsqlTransaction)transaction.GetDbTransaction();
        await ExecuteAsync(
            native,
            $"SELECT pg_catalog.set_config('{ProofDatabase.Setting}', '', true)"
        );
        await ExecuteAsync(native, "SET LOCAL search_path = public, pg_catalog");
        Assert.Null(await notes.Database.SqlQueryRaw<string>(SettingSql).SingleAsync(Token));

        await using var journal = operation.Adopting<JournalDatabase>(native.Connection!);
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            journal.Database.UseTransactionAsync(native, Token)
        );
        Assert.Contains("must already carry", failure.Message, StringComparison.Ordinal);
        Assert.Null(journal.Database.CurrentTransaction);
        await transaction.RollbackAsync(Token);
    }

    private static string Literal(string value) =>
        "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";

    private static async Task ExecuteAsync(NpgsqlTransaction transaction, string sql)
    {
        await using var command = new NpgsqlCommand(sql, transaction.Connection, transaction);
        await command.ExecuteNonQueryAsync(Token);
    }
}
