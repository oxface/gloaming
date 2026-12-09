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
            // Check the actual column type as well as the policy text: a fixed-width text cast
            // can resemble PostgreSQL's implicit cast on a supported varchar column.
            {
                $"""
                DROP POLICY gloaming_tenant ON {Audit};
                ALTER TABLE {Audit} ALTER COLUMN tenant_key TYPE character(200);
                CREATE POLICY gloaming_tenant ON {Audit} FOR ALL TO PUBLIC
                    USING (tenant_key::text COLLATE "C" = NULLIF(current_setting('consumer.tenant_id', true), ''))
                    WITH CHECK (tenant_key::text COLLATE "C" = NULLIF(current_setting('consumer.tenant_id', true), ''))
                """,
                $"{Audit}: policy column tenant_key has unexpected type character; expected text or character varying."
            },
            {
                $"""
                CREATE OPERATOR workspace.=== (
                    FUNCTION = pg_catalog.texteq, LEFTARG = text, RIGHTARG = text);
                ALTER POLICY gloaming_tenant ON {Audit}
                    USING (tenant_key COLLATE "C" OPERATOR(workspace.===)
                        NULLIF(current_setting('consumer.tenant_id', true), ''));
                """,
                $"{Audit}: policy gloaming_tenant depends on an unexpected operator."
            },
            {
                $"ALTER POLICY gloaming_tenant ON {Audit} WITH CHECK (true)",
                $"{Audit}: policy gloaming_tenant WITH CHECK"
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
            { "ALTER ROLE {role} CREATEROLE", "role {role}: has CREATEROLE." },
            { "ALTER ROLE {role} REPLICATION", "role {role}: has REPLICATION." },
            {
                "CREATE ROLE {role}_bypass NOLOGIN BYPASSRLS; GRANT {role}_bypass TO {role}",
                "role {role}: is a member of privileged role {role}_bypass (has BYPASSRLS)."
            },
            {
                "GRANT pg_execute_server_program TO {role}",
                "role {role}: is a member of privileged role pg_execute_server_program (is a server file or program role)."
            },
            {
                "GRANT pg_read_server_files TO {role}",
                "role {role}: is a member of privileged role pg_read_server_files (is a server file or program role)."
            },
            {
                "GRANT pg_write_server_files TO {role}",
                "role {role}: is a member of privileged role pg_write_server_files (is a server file or program role)."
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

    [Theory]
    [InlineData("SUPERUSER", "is a superuser")]
    [InlineData("BYPASSRLS", "has BYPASSRLS")]
    [InlineData("CREATEROLE", "has CREATEROLE")]
    [InlineData("REPLICATION", "has REPLICATION")]
    public async Task RejectsTransitiveMembershipInARoleWithAPrivilegedAttribute(
        string attribute,
        string reason
    )
    {
        await using var proof = await LedgerDatabase.CreateProofAsync(postgres, Token);
        string privileged = proof.Role + "_privileged";
        string group = proof.Role + "_group";
        await proof.AdminSqlAsync(
            $"""
            CREATE ROLE {privileged} NOLOGIN {attribute};
            CREATE ROLE {group} NOLOGIN;
            GRANT {privileged} TO {group};
            GRANT {group} TO {proof.Role} WITH INHERIT FALSE, SET FALSE;
            """,
            Token
        );
        await AssertRoleViolationAsync(
            proof,
            $"is a member of privileged role {privileged} ({reason})."
        );
    }

    [Theory]
    [InlineData("pg_execute_server_program")]
    [InlineData("pg_read_server_files")]
    [InlineData("pg_write_server_files")]
    public async Task RejectsTransitiveMembershipInAServerFileOrProgramRole(string privileged)
    {
        await using var proof = await LedgerDatabase.CreateProofAsync(postgres, Token);
        string group = proof.Role + "_group";
        await proof.AdminSqlAsync(
            $"""
            CREATE ROLE {group} NOLOGIN;
            GRANT {privileged} TO {group};
            GRANT {group} TO {proof.Role} WITH INHERIT FALSE, SET FALSE;
            """,
            Token
        );
        await AssertRoleViolationAsync(
            proof,
            $"is a member of privileged role {privileged} (is a server file or program role)."
        );
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RejectsOwnershipOfTheConnectedDatabaseApartFromTableOwnership(
        bool throughMembership
    )
    {
        await using var proof = await LedgerDatabase.CreateProofAsync(postgres, Token);
        using var identifiers = new NpgsqlCommandBuilder();
        string database = identifiers.QuoteIdentifier(
            new NpgsqlConnectionStringBuilder(proof.Admin).Database!
        );
        string owner = proof.Role;
        if (throughMembership)
        {
            owner += "_db_owner";
            string group = proof.Role + "_group";
            await proof.AdminSqlAsync(
                $"""
                CREATE ROLE {owner} NOLOGIN;
                CREATE ROLE {group} NOLOGIN;
                GRANT {owner} TO {group};
                GRANT {group} TO {proof.Role} WITH INHERIT FALSE, SET FALSE;
                """,
                Token
            );
        }

        await proof.AdminSqlAsync($"ALTER DATABASE {database} OWNER TO {owner}", Token);
        await AssertRoleViolationAsync(
            proof,
            throughMembership
                ? $"is a member of the owner role {owner} of database {database.Trim('"')}."
                : $"owns database {database.Trim('"')}."
        );
    }

    // A schema owner can grant CREATE back to itself, so revoking it doesn't make ownership safe.
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task RejectsOwnershipOfASelectedTablesSchemaWhateverItsCreatePrivilege(
        bool throughMembership,
        bool createRevoked
    )
    {
        await using var proof = await LedgerDatabase.CreateProofAsync(postgres, Token);
        string owner = proof.Role;
        if (throughMembership)
        {
            owner += "_schema_owner";
            string group = proof.Role + "_group";
            await proof.AdminSqlAsync(
                $"""
                CREATE ROLE {owner} NOLOGIN;
                CREATE ROLE {group} NOLOGIN;
                GRANT {owner} TO {group};
                GRANT {group} TO {proof.Role} WITH INHERIT FALSE, SET FALSE;
                """,
                Token
            );
        }

        await proof.AdminSqlAsync($"ALTER SCHEMA workspace OWNER TO {owner}", Token);
        if (createRevoked)
            await proof.AdminSqlAsync($"REVOKE CREATE ON SCHEMA workspace FROM {owner}", Token);

        await using var model = Ledger(proof);
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            TenantRowSecurityInventory.VerifyAsync(model, proof.Runtime, Token)
        );
        Assert.Contains(
            throughMembership
                ? $"role {proof.Role}: is a member of the owner role {owner} of schema workspace."
                : $"role {proof.Role}: owns schema workspace.",
            failure.Message,
            StringComparison.Ordinal
        );
        if (createRevoked || throughMembership)
            Assert.DoesNotContain(
                "has CREATE on schema",
                failure.Message,
                StringComparison.Ordinal
            );
    }

    private static async Task AssertRoleViolationAsync(ProofDatabase proof, string reason)
    {
        await using var model = Ledger(proof);
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            TenantRowSecurityInventory.VerifyAsync(model, proof.Runtime, Token)
        );
        Assert.Contains($"role {proof.Role}: {reason}", failure.Message, StringComparison.Ordinal);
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

    [Fact]
    public async Task UnqualifiedMappingChecksTheFirstRelationInTheRuntimeSearchPath()
    {
        await using var proof = await LedgerDatabase.CreateProofAsync(postgres, Token);
        await proof.AdminSqlAsync(
            $"CREATE SCHEMA first_schema; GRANT USAGE ON SCHEMA first_schema TO {proof.Role}",
            Token
        );
        string runtime = new NpgsqlConnectionStringBuilder(proof.Runtime)
        {
            SearchPath = "first_schema, workspace",
        }.ConnectionString;
        await using var model = new UnqualifiedDatabase(
            new DbContextOptionsBuilder<UnqualifiedDatabase>().UseNpgsql(runtime).Options
        );
        var verified = await TenantRowSecurityInventory.VerifyAsync(model, runtime, Token);
        Assert.Equal(Audit, Assert.Single(verified).Table);

        await proof.AdminSqlAsync("CREATE VIEW first_schema.ledger_audit AS SELECT 1 AS id", Token);
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            TenantRowSecurityInventory.VerifyAsync(model, runtime, Token)
        );
        Assert.Contains(
            "first_schema.ledger_audit: the resolved relation is not a table.",
            failure.Message,
            StringComparison.Ordinal
        );
    }

    private sealed class UnqualifiedDatabase(DbContextOptions<UnqualifiedDatabase> options)
        : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            var audit = modelBuilder.Entity<LedgerAudit>().ToTable("ledger_audit");
            audit.Property(row => row.TenantKey).HasColumnName("tenant_key");
            audit.WithRlsPolicy(nameof(LedgerAudit.TenantKey), LedgerDatabase.Setting);
        }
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
