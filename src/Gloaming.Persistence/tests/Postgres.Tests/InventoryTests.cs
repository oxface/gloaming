using Gloaming.Persistence.EntityFrameworkCore.Postgres;
using Gloaming.Tenancy;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Gloaming.Persistence.Postgres.Tests;

// Deployed-policy verifier (ADR 0041, G2a) with the restricted runtime login of each proof database.
public sealed class InventoryTests(PostgreSqlFixture postgres) : IClassFixture<PostgreSqlFixture>
{
    private const string Entries = "workspace.\"Ledger Entries\"";
    private const string Audit = "workspace.ledger_audit";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task PassesOnTheRestrictedTextUuidAndPolicyOnlyProofDatabases()
    {
        await using (var proof = await ProofDatabase.CreateAsync(postgres, Token))
        {
            using var tenancy = new TenantContextAccessor();
            await using var model = new ConsumerDatabase(
                new DbContextOptionsBuilder<ConsumerDatabase>().UseNpgsql(proof.Admin).Options,
                tenancy
            );
            var table = Assert.Single(
                await TenantRowSecurityInventory.VerifyAsync(model, proof.Runtime, Token)
            );
            Assert.Equal(
                ("workspace.\"Owned Notes\"", "Partition\"Key", ProofDatabase.Setting),
                (table.Table, table.Column, table.Setting)
            );
            Assert.Equal(TenantColumnType.Text, table.ColumnType);
            Assert.Empty(table.RestrictivePolicies);
        }

        await using (var proof = await LedgerDatabase.CreateProofAsync(postgres, Token))
        {
            await using var model = Ledger(proof);
            var tables = await TenantRowSecurityInventory.VerifyAsync(model, proof.Runtime, Token);
            Assert.Equal(
                [
                    (Entries, "Owner\"Id", TenantColumnType.Uuid),
                    (Audit, "tenant_key", TenantColumnType.Text),
                ],
                tables.Select(table => (table.Table, table.Column, table.ColumnType)).Order()
            );
        }

        await using (var proof = await AuditHistoryDatabase.CreateProofAsync(postgres, Token))
        {
            await using var model = AuditHistoryDatabase.ForAdmin(proof.Admin);
            var table = Assert.Single(
                await TenantRowSecurityInventory.VerifyAsync(model, proof.Runtime, Token)
            );
            Assert.Equal(("workspace.history", "tenant_key"), (table.Table, table.Column));
        }
    }

    [Fact]
    public async Task ReportsRestrictivePoliciesWithoutFailing()
    {
        await using var proof = await LedgerDatabase.CreateProofAsync(postgres, Token);
        await proof.AdminSqlAsync(
            $"CREATE POLICY narrow ON {Audit} AS RESTRICTIVE FOR DELETE USING (false)",
            Token
        );
        await using var model = Ledger(proof);
        var tables = await TenantRowSecurityInventory.VerifyAsync(model, proof.Runtime, Token);
        Assert.Equal(["narrow"], tables.Single(table => table.Table == Audit).RestrictivePolicies);
    }

    public static TheoryData<string, string> Faults =>
        new()
        {
            { $"DROP TABLE {Audit}", $"{Audit}: table not found." },
            {
                $"ALTER TABLE {Audit} DISABLE ROW LEVEL SECURITY",
                $"{Audit}: ROW LEVEL SECURITY is not enabled."
            },
            {
                $"ALTER TABLE {Audit} NO FORCE ROW LEVEL SECURITY",
                $"{Audit}: FORCE ROW LEVEL SECURITY is not set."
            },
            {
                $"CREATE POLICY wide ON {Entries} FOR SELECT USING (true)",
                $"{Entries}: extra permissive policy wide widens access."
            },
            // Missing policy on the policy-only table.
            {
                $"DROP POLICY gloaming_tenant ON {Audit}",
                $"{Audit}: policy gloaming_tenant is missing."
            },
            {
                Replace(
                    Audit,
                    "action COLLATE \"C\" = NULLIF(current_setting('consumer.tenant_id', true), '')"
                ),
                $"{Audit}: policy gloaming_tenant USING"
            },
            {
                Replace(
                    Audit,
                    "tenant_key COLLATE \"C\" = NULLIF(current_setting('consumer.other', true), '')"
                ),
                "is not the text predicate on column tenant_key for setting 'consumer.tenant_id'."
            },
            // The rejected column cast: a text comparison on the uuid table.
            {
                Replace(
                    Entries,
                    "\"Owner\"\"Id\"::text = NULLIF(current_setting('consumer.tenant_id', true), '')"
                ),
                $"{Entries}: policy gloaming_tenant WITH CHECK"
            },
            // Same text without COLLATE "C": case-insensitive columns would match other tenants.
            {
                Replace(
                    Audit,
                    "tenant_key = NULLIF(current_setting('consumer.tenant_id', true), '')"
                ),
                "is not the text predicate on column tenant_key"
            },
            {
                $"""
                DROP POLICY gloaming_tenant ON {Audit};
                CREATE POLICY gloaming_tenant ON {Audit} AS RESTRICTIVE FOR ALL
                    USING (tenant_key COLLATE "C" = NULLIF(current_setting('consumer.tenant_id', true), ''))
                    WITH CHECK (tenant_key COLLATE "C" = NULLIF(current_setting('consumer.tenant_id', true), ''))
                """,
                $"{Audit}: policy gloaming_tenant must be permissive FOR ALL TO PUBLIC."
            },
            { "ALTER ROLE {role} BYPASSRLS", "role {role}: has BYPASSRLS." },
            { "ALTER ROLE {role} SUPERUSER", "role {role}: is a superuser." },
            {
                "CREATE ROLE {role}_bypass NOLOGIN BYPASSRLS; GRANT {role}_bypass TO {role}",
                "role {role}: is a member of a superuser or BYPASSRLS role."
            },
            {
                $"ALTER TABLE {Audit} OWNER TO {{role}}",
                $"{Audit}: runtime role {{role}} owns it or is a member of its owner."
            },
            {
                $"CREATE ROLE {{role}}_owner NOLOGIN; ALTER TABLE {Entries} OWNER TO {{role}}_owner; GRANT {{role}}_owner TO {{role}}",
                $"{Entries}: runtime role {{role}} owns it or is a member of its owner."
            },
            {
                "GRANT CREATE ON SCHEMA workspace TO {role}",
                "role {role}: has CREATE on schema workspace."
            },
            {
                $"ALTER ROLE {{role}} SET {LedgerDatabase.Setting} = 'unsafe-default'",
                $"role {{role}}: setting '{LedgerDatabase.Setting}' has a non-empty baseline."
            },
        };

    [Theory]
    [MemberData(nameof(Faults))]
    public async Task FailsNamingTheTableOrRoleAndTheViolatedRule(string fault, string expected)
    {
        await using var proof = await LedgerDatabase.CreateProofAsync(postgres, Token);
        await proof.AdminSqlAsync(
            fault.Replace("{role}", proof.Role, StringComparison.Ordinal),
            Token
        );
        await using var model = Ledger(proof);
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            TenantRowSecurityInventory.VerifyAsync(model, proof.Runtime, Token)
        );
        Assert.Contains(
            expected.Replace("{role}", proof.Role, StringComparison.Ordinal),
            failure.Message,
            StringComparison.Ordinal
        );
    }

    [Fact]
    public async Task APolicyOnlyContextFailsClosedWithoutATransactionAndIsScopedWithOne()
    {
        await using var proof = await AuditHistoryDatabase.CreateProofAsync(postgres, Token);
        await using var operation = new AuditHistoryOperation(
            proof.Runtime,
            AuditHistoryDatabase.Alpha
        );
        var history = operation.Database.History;
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            history.Select(row => row.Action).ToArrayAsync(Token)
        );
        Assert.Contains("Begin the owning native", failure.Message, StringComparison.Ordinal);

        await using var transaction = await operation.Database.Database.BeginTransactionAsync(
            Token
        );
        // Beta's row and the NULL tenant_key row are invisible.
        Assert.Equal(["Alpha"], await history.Select(row => row.Action).ToArrayAsync(Token));
        // WITH CHECK rejects a NULL tenant_key, even through raw SQL.
        var insert = await Assert.ThrowsAsync<PostgresException>(() =>
            operation.Database.Database.ExecuteSqlRawAsync(
                """
                INSERT INTO workspace.history (id, occurred_at, actor_kind, source, action,
                    subject_type, outcome, schema_version, details, tenant_key)
                VALUES (gen_random_uuid(), now(), 1, 'proof', 'Null', 'note', 'ok', 1, '{{}}', NULL)
                """,
                Token
            )
        );
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, insert.SqlState);
    }

    [Fact]
    public async Task AContextWithoutSelectedTablesIsRefusedBeforeConnecting()
    {
        await using var model = new UnselectedDatabase(
            new DbContextOptionsBuilder<UnselectedDatabase>()
                .UseNpgsql("Host=127.0.0.1;Port=1;Database=unused")
                .Options
        );
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            TenantRowSecurityInventory.VerifyAsync(
                model,
                "Host=127.0.0.1;Port=1;Database=unused",
                Token
            )
        );
        Assert.Contains("selects no tables", failure.Message, StringComparison.Ordinal);
    }

    private static LedgerDatabase Ledger(ProofDatabase proof) =>
        new(
            new DbContextOptionsBuilder<LedgerDatabase>().UseNpgsql(proof.Admin).Options,
            new TenantContextAccessor()
        );

    private static string Replace(string table, string predicate) => $"""
        DROP POLICY gloaming_tenant ON {table};
        CREATE POLICY gloaming_tenant ON {table} FOR ALL TO PUBLIC
            USING ({predicate}) WITH CHECK ({predicate});
        """;

    private sealed class UnselectedDatabase(DbContextOptions<UnselectedDatabase> options)
        : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.Entity<LedgerAudit>().ToTable("ledger_audit");
    }
}
