using System.Text.Json;
using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Tests.Infrastructure;
using Npgsql;

namespace Gloaming.Messaging.Postgres.Tests;

// Beside the shared cases, a column whose type is a domain, a NOT NULL that is not valid, a collation of the application's, and a
// quoted name.
public sealed class ColumnVerificationTests(PostgreSqlFixture postgres)
    : ColumnVerificationBehaviour
{
    private static readonly StorageTable Outbox = new("public", "outbox");

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    protected override async Task<TableVerificationHarness> HarnessAsync() =>
        await PostgresTableVerificationHarness.CreateAsync(postgres);

    // The column's type fills it, so an insert that leaves it out succeeds.
    [Fact]
    public async Task OwnColumn_RequiredWithItsDomainsDefault_PassesVerification()
    {
        await using var harness = await PostgresTableVerificationHarness.CreateAsync(postgres);
        await harness.ExecuteAsync(
            PostgresMessagingSchema.CreateOutboxTableSql(Outbox)
                + """

                CREATE DOMAIN region AS text DEFAULT 'eu';
                ALTER TABLE outbox ADD COLUMN region region NOT NULL;
                """
        );

        await PostgresMessagingSchema.VerifyOutboxTableAsync(harness.Connection, Outbox, Token);
    }

    // PostgreSQL's catalog calls such a column nullable, and a domain over the required one too.
    [Theory]
    [InlineData("CREATE DOMAIN region AS text NOT NULL;")]
    [InlineData("CREATE DOMAIN required AS text NOT NULL; CREATE DOMAIN region AS required;")]
    public async Task OwnColumn_RequiredByItsDomainWithoutADefault_FailsVerificationAsItFailsTheStore(
        string domain
    )
    {
        await using var harness = await PostgresTableVerificationHarness.CreateAsync(postgres);
        var ddl = harness.Texts.Single(text => text.Role == "outbox");

        string[] differences = await harness.DifferencesAsync(
            ddl,
            [Outbox],
            $"{domain}{ddl.Create([Outbox])}ALTER TABLE outbox ADD COLUMN region region;"
        );

        var failure = await EnqueueRefusedAsync(harness);
        Assert.Equal(PostgresErrorCodes.NotNullViolation, failure.SqlState);
        Assert.Contains("column region ", Assert.Single(differences), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("CREATE DOMAIN region AS text NOT NULL DEFAULT 'eu';", "")]
    [InlineData("CREATE DOMAIN region AS text NOT NULL;", "DEFAULT 'eu'")]
    public async Task OwnColumn_RequiredByItsDomainWithADefault_PassesVerification(
        string domain,
        string columnDefault
    )
    {
        await using var harness = await PostgresTableVerificationHarness.CreateAsync(postgres);
        var ddl = harness.Texts.Single(text => text.Role == "outbox");

        Assert.Empty(
            await harness.DifferencesAsync(
                ddl,
                [Outbox],
                $"{domain}{ddl.Create([Outbox])}ALTER TABLE outbox ADD COLUMN region region {columnDefault};"
            )
        );
    }

    // The DDL text asks for neither constraint, so the stores don't count on them.
    [Fact]
    public async Task OwnNotNull_ThatIsNotValid_PassesVerification()
    {
        await using var harness = await PostgresTableVerificationHarness.CreateAsync(postgres);
        var ddl = harness.Texts.Single(text => text.Role == "outbox");

        Assert.Empty(
            await harness.DifferencesAsync(
                ddl,
                [Outbox],
                $"""
                {ddl.Create([Outbox])}
                ALTER TABLE outbox ADD COLUMN region text DEFAULT 'eu';
                ALTER TABLE outbox ADD CONSTRAINT own_region NOT NULL region NOT VALID,
                    ADD CONSTRAINT own_tenant NOT NULL tenant_key NOT VALID;
                """
            )
        );
    }

    // In this session the DDL text's own type name would find the application's type.
    [Fact]
    public async Task ColumnOfAnotherSchemasType_WithTheSameName_FailsVerificationByItsName()
    {
        await using var harness = await PostgresTableVerificationHarness.CreateAsync(postgres);
        await harness.ExecuteAsync(
            "CREATE DOMAIN public.jsonb AS pg_catalog.jsonb;"
                + PostgresMessagingSchema
                    .CreateOutboxTableSql(Outbox)
                    .Replace("payload jsonb", "payload public.jsonb", StringComparison.Ordinal)
                + "SET search_path = public, pg_catalog;"
        );

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            PostgresMessagingSchema.VerifyOutboxTableAsync(harness.Connection, Outbox, Token)
        );

        Assert.Contains(
            "column payload ",
            Assert.Single(failure.Message.Split('\n')[1..]),
            StringComparison.Ordinal
        );
    }

    // In this session the DDL text's own collation name would find the application's collation.
    [Fact]
    public async Task ColumnOfAnotherSchemasCollation_WithTheSameName_FailsVerificationByItsName()
    {
        await using var harness = await PostgresTableVerificationHarness.CreateAsync(postgres);
        var table = new StorageTable("public", "due_intents");
        await harness.ExecuteAsync(
            "CREATE COLLATION public.\"C\" FROM pg_catalog.\"C\";"
                + PostgresMessagingSchema
                    .CreateDueIntentTableSql(table)
                    .Replace(
                        "scope_key character varying(256) COLLATE \"C\"",
                        "scope_key character varying(256) COLLATE public.\"C\"",
                        StringComparison.Ordinal
                    )
                + "SET search_path = public, pg_catalog;"
        );

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            PostgresMessagingSchema.VerifyDueIntentTableAsync(harness.Connection, table, Token)
        );

        Assert.Contains(
            "column scope_key ",
            Assert.Single(failure.Message.Split('\n')[1..]),
            StringComparison.Ordinal
        );
    }

    // PostgreSQL holds only identical names equal, and folds the store's unquoted one to lower
    // case.
    [Fact]
    public async Task Column_QuotedInOtherCase_FailsVerificationByItsNameAsItFailsTheStore()
    {
        await using var harness = await PostgresTableVerificationHarness.CreateAsync(postgres);
        var ddl = harness.Texts.Single(text => text.Role == "outbox");

        string[] differences = await harness.DifferencesAsync(
            ddl,
            [Outbox],
            new DdlText(ddl.Create([Outbox])).Rename("causation_id", "\"Causation_Id\"")
        );

        var failure = await EnqueueRefusedAsync(harness);
        Assert.Equal(PostgresErrorCodes.UndefinedColumn, failure.SqlState);
        Assert.Contains(
            "column causation_id ",
            Assert.Single(differences),
            StringComparison.Ordinal
        );
    }

    private static async Task<PostgresException> EnqueueRefusedAsync(
        PostgresTableVerificationHarness harness
    )
    {
        await using var transaction = await harness.Connection.BeginTransactionAsync(Token);
        return await Assert.ThrowsAsync<PostgresException>(() =>
            new PostgresOutbox<BillingStore>(Outbox).EnqueueAsync(
                transaction,
                new(
                    Guid.NewGuid(),
                    "billing",
                    "invoiced",
                    1,
                    JsonSerializer.SerializeToElement(new { })
                ),
                Token
            )
        );
    }
}
