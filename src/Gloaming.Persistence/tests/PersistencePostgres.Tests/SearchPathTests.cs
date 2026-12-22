using System.Data;
using Gloaming.Persistence.EntityFrameworkCore.Postgres;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Gloaming.Persistence.Postgres.Tests;

// The interceptor's setup and adoption-check SQL call pg_catalog.current_setting and
// pg_catalog.set_config, compare with OPERATOR(pg_catalog.=) and compare under pg_catalog."C",
// so functions, an operator or a collation of the same name earlier on the search path can't
// fake the tenant setting. Each shadow below lies
// in the direction that would weaken isolation. The shadows live in each proof's own database,
// and the search_path default is set only on that proof's own runtime role, which disposal drops.
public sealed class SearchPathTests(PostgreSqlFixture postgres)
{
    private const string SettingSql = """
        SELECT CASE WHEN setting OPERATOR(pg_catalog.=) '' THEN NULL ELSE setting END AS "Value"
        FROM (SELECT pg_catalog.current_setting('consumer.partition_key', true) AS setting) AS probe
        """;

    // The value AuthorizingRoleDefaultAsync sets as the role's baseline.
    private const string Forged = "unsafe-default";

    // An equality operator for text that also matches the forged value, in the direction that
    // would waive the empty-baseline refusal and accept a changed adopted setting. Its function
    // qualifies its own comparisons, so it can't recurse through itself.
    private const string LenientEquals = $"""
        CREATE FUNCTION public.lenient_equals(text, text) RETURNS boolean
            LANGUAGE sql AS $$
            SELECT pg_catalog.texteq($1, $2) OR pg_catalog.texteq($1, '{Forged}')
            $$;
        CREATE OPERATOR public.= (
            FUNCTION = public.lenient_equals, LEFTARG = text, RIGHTARG = text
        );
        """;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // A non-empty baseline under an equality operator that calls it empty, on the runtime role's
    // default search path: setup must still refuse it, at the transaction or at the open.
    [Theory]
    [InlineData(RlsScope.Transaction)]
    [InlineData(RlsScope.TransactionOrConnection)]
    public async Task AuthorizingSessionDefault_BehindAShadowingEqualsOperator_IsStillRejected(
        RlsScope scope
    )
    {
        await using var proof = await JournalDatabase.CreateProofAsync(postgres, Token);
        await proof.AdminSqlAsync(
            $"""
            {LenientEquals}
            ALTER ROLE "{proof.Role}" SET search_path = public, pg_catalog;
            """,
            Token
        );
        await proof.AuthorizingRoleDefaultAsync(Token);
        await using var operation = new AdoptionOperation(proof, ProofDatabase.Alpha, scope);
        var notes = operation.Notes;
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await notes.Database.OpenConnectionAsync(Token);
            await notes.Database.BeginTransactionAsync(Token);
        });
        Assert.Equal(
            "RLS requires an empty tenant baseline and successful tenant setup.",
            failure.Message
        );
        Assert.Null(notes.Database.CurrentTransaction);
        if (scope == RlsScope.TransactionOrConnection)
            Assert.Equal(ConnectionState.Closed, notes.Database.GetDbConnection().State);

        // The shadow is in force on the runtime role's sessions. ProofDatabase pools one
        // backend, which the failed operation may still hold, so probe outside the pool.
        await using var runtime = new NpgsqlConnection(
            new NpgsqlConnectionStringBuilder(proof.Runtime) { Pooling = false }.ConnectionString
        );
        await runtime.OpenAsync(Token);
        await using var shadowed = new NpgsqlCommand(
            "SELECT pg_catalog.current_setting('consumer.partition_key') = ''",
            runtime
        );
        Assert.Equal(true, await shadowed.ExecuteScalarAsync(Token));
    }

    // A set_config that reports success without setting anything, on the runtime role's
    // default search path: setup must still set the transaction or session value.
    [Theory]
    [InlineData(RlsScope.Transaction)]
    [InlineData(RlsScope.TransactionOrConnection)]
    public async Task TenantSetting_WithAShadowingSetConfigFunction_IsStillSet(RlsScope scope)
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

    // Shadows first on this transaction's search path that would accept a setting the owner's
    // tenant no longer matches exactly: a current_setting that reports the tenant for a
    // cleared setting, a case-insensitive "C" collation for a case-changed setting, and an
    // equality operator that also matches the forged value. The adoption check must still
    // reject each.
    [Theory]
    [InlineData("current_setting")]
    [InlineData("collation")]
    [InlineData("operator")]
    public async Task Adoption_WithShadowsOnTheSearchPath_StillRequiresTheExactTenantSetting(
        string shadow
    )
    {
        await using var proof = await JournalDatabase.CreateProofAsync(postgres, Token);
        await proof.AdminSqlAsync(
            shadow switch
            {
                "collation" => """
                CREATE COLLATION public."C" (
                    provider = icu, locale = 'und-u-ks-level2', deterministic = false
                );
                """,
                "operator" => LenientEquals,
                _ => $"""
                CREATE FUNCTION public.current_setting(text, boolean) RETURNS text
                    LANGUAGE sql AS $$
                    SELECT COALESCE(
                        NULLIF(pg_catalog.current_setting($1, $2), ''),
                        {Literal(ProofDatabase.Alpha)}
                    )
                    $$;
                """,
            },
            Token
        );
        await using var operation = new AdoptionOperation(proof, ProofDatabase.Alpha);
        var notes = operation.Notes;
        await using var transaction = await notes.Database.BeginTransactionAsync(Token);
        var native = (NpgsqlTransaction)transaction.GetDbTransaction();
        string? value = shadow switch
        {
            "collation" => ProofDatabase.Alpha.ToUpperInvariant(),
            "operator" => Forged,
            _ => null,
        };
        await using (
            var set = new NpgsqlCommand(
                "SELECT pg_catalog.set_config(@setting, @value, true)",
                native.Connection,
                native
            )
        )
        {
            set.Parameters.AddWithValue("setting", ProofDatabase.Setting);
            set.Parameters.AddWithValue("value", value ?? "");
            await set.ExecuteNonQueryAsync(Token);
        }

        await ExecuteAsync(native, "SET LOCAL search_path = public, pg_catalog");
        Assert.Equal(
            value,
            await notes.Database.SqlQueryRaw<string>(SettingSql).SingleAsync(Token)
        );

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
