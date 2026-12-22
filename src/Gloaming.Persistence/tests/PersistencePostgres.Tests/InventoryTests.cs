using System.Collections.Concurrent;
using System.Diagnostics;
using Gloaming.Persistence.EntityFrameworkCore.Postgres;
using Gloaming.Tenancy;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Gloaming.Persistence.Postgres.Tests;

// Deployed-policy verifier (ADR 0041) with the restricted runtime login of each proof database.
public sealed class InventoryTests(PostgreSqlFixture postgres)
{
    private const string Entries = "workspace.\"Ledger Entries\"";
    private const string Audit = "workspace.ledger_audit";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Verification_OfRestrictedTextUuidAndPolicyOnlyDatabases_Passes()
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
            Assert.Empty(table.RestrictivePolicies);
        }

        await using (var proof = await LedgerDatabase.CreateProofAsync(postgres, Token))
        {
            await using var model = Ledger(proof);
            var tables = await TenantRowSecurityInventory.VerifyAsync(model, proof.Runtime, Token);
            Assert.Equal(
                [(Entries, "Owner\"Id"), (Audit, "tenant_key")],
                tables.Select(table => (table.Table, table.Column)).Order()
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
    public async Task RestrictivePolicy_OnASelectedTable_IsReportedWithoutFailingVerification()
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

    // PostgreSQL renders the predicate ApplyAsync deploys on a temporary copy of each column; the
    // deployed clauses must equal it exactly. The text column's case-insensitive collation and
    // the varchar length modifier are copied too.
    [Fact]
    public async Task PolicyPredicate_ForEachColumnType_MustMatchTheRenderedTextExactly()
    {
        await using var proof = await ProofDatabase.CreateAsync(
            postgres,
            ColumnTypesDatabase.ProvisionAsync,
            ColumnTypesDatabase.Tables,
            Token
        );
        await using var model = ColumnTypesDatabase.Create(proof.Admin);
        var tables = await TenantRowSecurityInventory.VerifyAsync(model, proof.Runtime, Token);
        Assert.Equal(
            [
                ("workspace.\"Varchar Keys\"", "Tenant Key"),
                ("workspace.text_keys", "tenant_key"),
                ("workspace.uuid_keys", "Tenant\"Id"),
            ],
            tables.Select(table => (table.Table, table.Column)).Order()
        );
        Assert.Equal(
            "character varying(200) COLLATE default, uuid, text COLLATE case_insensitive",
            await proof.AdminScalarAsync<string>(
                """
                SELECT string_agg(format_type(a.atttypid, a.atttypmod)
                    || coalesce(' COLLATE ' || c.collname, ''), ', ' ORDER BY a.attname COLLATE "C")
                FROM pg_attribute a LEFT JOIN pg_collation c ON c.oid = a.attcollation
                WHERE a.attname IN ('Tenant Key', 'tenant_key', 'Tenant"Id')
                """,
                Token
            )
        );

        await proof.AdminSqlAsync(
            Replace(
                "workspace.\"Varchar Keys\"",
                "\"Tenant Key\" COLLATE \"C\" = NULLIF(current_setting('consumer.tenant_id', true), '') OR true"
            ),
            Token
        );
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            TenantRowSecurityInventory.VerifyAsync(model, proof.Runtime, Token)
        );
        Assert.Contains(
            "workspace.\"Varchar Keys\": policy gloaming_tenant USING",
            failure.Message,
            StringComparison.Ordinal
        );
        Assert.Contains(
            "is not the text predicate on column \"Tenant Key\" for setting 'consumer.tenant_id'.",
            failure.Message,
            StringComparison.Ordinal
        );
        Assert.DoesNotContain("text_keys", failure.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("uuid_keys", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CollationSchema_WithoutUsage_FailsVerificationUntilUsageIsGranted()
    {
        await using var proof = await ProofDatabase.CreateAsync(
            postgres,
            ColumnTypesDatabase.ProvisionAsync,
            ColumnTypesDatabase.Tables,
            Token
        );
        await using var model = ColumnTypesDatabase.Create(proof.Admin);
        Assert.Equal(
            3,
            (await TenantRowSecurityInventory.VerifyAsync(model, proof.Runtime, Token)).Count
        );
        await proof.AdminSqlAsync(
            """
            CREATE SCHEMA collation_catalog;
            ALTER COLLATION workspace.case_insensitive SET SCHEMA collation_catalog;
            """,
            Token
        );
        const string relations = "SELECT COUNT(*) FROM pg_class WHERE relpersistence = 't'";
        long before = await proof.AdminScalarAsync<long>(relations, Token);
        Assert.Equal(0, before);

        // ProofDatabase pools one backend. Check its identity before and after denial so closing
        // the backend cannot account for the absence of probe tables.
        int pid = await RuntimePidAsync();
        var failure = await Assert.ThrowsAsync<PostgresException>(() =>
            TenantRowSecurityInventory.VerifyAsync(model, proof.Runtime, Token)
        );
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, failure.SqlState);
        Assert.Contains(
            "permission denied for schema collation_catalog",
            failure.MessageText,
            StringComparison.Ordinal
        );
        Assert.Equal(before, await proof.AdminScalarAsync<long>(relations, Token));
        Assert.Equal(pid, await RuntimePidAsync());

        await proof.AdminSqlAsync(
            $"GRANT USAGE ON SCHEMA collation_catalog TO {proof.Role}",
            Token
        );
        Assert.Equal(
            3,
            (await TenantRowSecurityInventory.VerifyAsync(model, proof.Runtime, Token)).Count
        );
        Assert.Equal(before, await proof.AdminScalarAsync<long>(relations, Token));
        Assert.Equal(pid, await RuntimePidAsync());

        async Task<int> RuntimePidAsync()
        {
            await using var connection = new NpgsqlConnection(proof.Runtime);
            await connection.OpenAsync(Token);
            return connection.ProcessID;
        }
    }

    [Fact]
    public async Task RuntimeLogin_WithoutTemporaryPrivilege_FailsVerificationNamingPrivilegeAndDatabase()
    {
        await using var proof = await LedgerDatabase.CreateProofAsync(postgres, Token);
        string database = new NpgsqlConnectionStringBuilder(proof.Admin).Database!;
        await proof.AdminSqlAsync($"REVOKE TEMPORARY ON DATABASE {database} FROM PUBLIC", Token);
        await using var model = Ledger(proof);
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            TenantRowSecurityInventory.VerifyAsync(model, proof.Runtime, Token)
        );
        Assert.StartsWith(
            $"PostgreSQL tenant row security verification requires the TEMPORARY privilege on database {database} for role {proof.Role}.",
            failure.Message,
            StringComparison.Ordinal
        );
        Assert.DoesNotContain("verification failed", failure.Message, StringComparison.Ordinal);

        // Granting it to the runtime login alone restores verification.
        await proof.AdminSqlAsync($"GRANT TEMPORARY ON DATABASE {database} TO {proof.Role}", Token);
        Assert.Equal(
            2,
            (await TenantRowSecurityInventory.VerifyAsync(model, proof.Runtime, Token)).Count
        );
    }

    [Fact]
    public async Task ProbeTables_AfterPassingOrFailingVerification_AreNotLeftBehind()
    {
        await using var proof = await LedgerDatabase.CreateProofAsync(postgres, Token);
        await using var model = Ledger(proof);
        const string Relations = """
            SELECT format('%s relations, %s temporary, %s schemas',
                (SELECT count(*) FROM pg_class),
                (SELECT count(*) FROM pg_class WHERE relpersistence = 't'),
                (SELECT count(*) FROM pg_namespace))
            """;
        string before = await proof.AdminScalarAsync<string>(Relations, Token);
        Assert.Contains(" 0 temporary,", before, StringComparison.Ordinal);

        await TenantRowSecurityInventory.VerifyAsync(model, proof.Runtime, Token);
        Assert.Equal(before, await proof.AdminScalarAsync<string>(Relations, Token));

        await proof.AdminSqlAsync(
            $"ALTER POLICY gloaming_tenant ON {Audit} WITH CHECK (true)",
            Token
        );
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            TenantRowSecurityInventory.VerifyAsync(model, proof.Runtime, Token)
        );
        Assert.Equal(before, await proof.AdminScalarAsync<string>(Relations, Token));
    }

    // The catalog checks run in the transaction that starts READ ONLY. The probe's DDL comes only
    // in a later command that sets READ WRITE, which PostgreSQL refuses inside a read-only
    // transaction or after its first query, so the probe can't share that transaction.
    [Fact]
    public async Task VerificationStatements_ForCatalogAndProbe_RunReadOnlyThenReadWrite()
    {
        await using var proof = await LedgerDatabase.CreateProofAsync(postgres, Token);
        string database = new NpgsqlConnectionStringBuilder(proof.Runtime).Database!;
        var commands = new ConcurrentQueue<string>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Npgsql",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) =>
                ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                if (
                    activity.GetTagItem("db.namespace") as string == database
                    && activity.GetTagItem("db.query.text") is string text
                )
                    commands.Enqueue(text);
            },
        };
        ActivitySource.AddActivityListener(listener);
        await using var model = Ledger(proof);
        await TenantRowSecurityInventory.VerifyAsync(model, proof.Runtime, Token);

        string[] sent = [.. commands];
        Assert.StartsWith("SET TRANSACTION READ ONLY;", sent[0], StringComparison.Ordinal);
        Assert.Contains(sent[1..^1], command =>
            command.Contains("FROM pg_policy p WHERE", StringComparison.Ordinal)
        );
        Assert.All(sent[..^1], command =>
            Assert.DoesNotContain("CREATE TEMPORARY", command, StringComparison.Ordinal)
        );
        Assert.StartsWith("SET TRANSACTION READ WRITE;", sent[^1], StringComparison.Ordinal);
        Assert.Equal(2, sent[^1].Split("CREATE TEMPORARY TABLE pg_temp.").Length - 1);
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
            // The lane's policy name is no exemption on a table whose model declares no lane.
            {
                $$"""
                CREATE ROLE {role}_lane NOLOGIN;
                CREATE POLICY gloaming_tenant_exempt ON {{Audit}} FOR ALL TO {role}_lane
                    USING (true) WITH CHECK (true);
                """,
                $"{Audit}: extra permissive policy gloaming_tenant_exempt widens access."
            },
            // Missing policy on the policy-only table.
            {
                $"DROP POLICY gloaming_tenant ON {Audit}",
                $"{Audit}: policy gloaming_tenant is missing."
            },
            {
                $"DROP POLICY gloaming_tenant ON {Audit}; ALTER TABLE {Audit} RENAME COLUMN tenant_key TO other_key",
                $"{Audit}: policy column tenant_key is missing."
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
            {
                $"""
                DROP POLICY gloaming_tenant ON {Audit};
                CREATE POLICY gloaming_tenant ON {Audit} FOR ALL TO PUBLIC
                    USING (tenant_key COLLATE "C" = NULLIF(current_setting('consumer.tenant_id', true), ''))
                """,
                $"{Audit}: policy gloaming_tenant WITH CHECK (none) is not the text predicate"
            },
            {
                Replace(
                    Audit,
                    "tenant_key COLLATE \"C\" = NULLIF(current_setting('consumer.tenant_id', true), '') OR true"
                ),
                $"{Audit}: policy gloaming_tenant USING"
            },
            {
                Replace(
                    Entries,
                    "\"Owner\"\"Id\" = NULLIF(current_setting('consumer.tenant_id', true), '')::uuid OR true"
                ),
                $"{Entries}: policy gloaming_tenant USING"
            },
            {
                Replace(
                    Audit,
                    "tenant_key COLLATE \"POSIX\" = NULLIF(current_setting('consumer.tenant_id', true), '')"
                ),
                "is not the text predicate on column tenant_key"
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
            // Row security governs none of these three: TRUNCATE empties every tenant's rows, a
            // foreign key checks other tenants' keys, and a trigger runs in other sessions.
            {
                $"GRANT TRUNCATE ON {Audit} TO {{role}}",
                $"{Audit}: runtime role {{role}} holds TRUNCATE, which row security does not govern."
            },
            {
                $"GRANT REFERENCES ON {Entries} TO {{role}}",
                $"{Entries}: runtime role {{role}} holds REFERENCES, which row security does not govern."
            },
            {
                $"GRANT REFERENCES (tenant_key) ON {Audit} TO {{role}}",
                $"{Audit}: runtime role {{role}} holds REFERENCES, which row security does not govern."
            },
            {
                $"GRANT TRIGGER ON {Audit} TO {{role}}",
                $"{Audit}: runtime role {{role}} holds TRIGGER, which row security does not govern."
            },
            {
                $"GRANT ALL ON {Entries} TO {{role}}",
                $"{Entries}: runtime role {{role}} holds TRUNCATE, REFERENCES, TRIGGER, which row security does not govern."
            },
            {
                $"GRANT TRUNCATE ON {Audit} TO PUBLIC",
                $"{Audit}: runtime role {{role}} holds TRUNCATE, which row security does not govern."
            },
            // Membership counts whatever INHERIT and SET it grants, as for privileged roles.
            {
                $$"""
                CREATE ROLE {role}_maintenance NOLOGIN;
                GRANT TRIGGER ON {{Entries}} TO {role}_maintenance;
                GRANT {role}_maintenance TO {role} WITH INHERIT FALSE, SET FALSE;
                """,
                $"{Entries}: runtime role {{role}} holds TRIGGER, which row security does not govern."
            },
        };

    // A query that names a partition or an inheritance relative applies only that relation's own
    // policies, and default privileges often grant DML on every new table. Each shape below lets
    // the runtime login read rows of the selected table without its policy, or would once a
    // partition is added, so the verifier refuses any selected table in such a tree.
    [Theory]
    [InlineData("partitioned")]
    [InlineData("partitioned without partitions")]
    [InlineData("partition")]
    [InlineData("inheritance parent")]
    [InlineData("inheritance child")]
    public async Task PartitionedOrInheritanceTable_WithRelativesOutsideThePolicy_FailsVerification(
        string shape
    )
    {
        const string Policy =
            "tenant_key COLLATE \"C\" = NULLIF(current_setting('consumer.tenant_id', true), '')";
        await using var proof = await LedgerDatabase.CreateProofAsync(postgres, Token);
        string? relative = shape switch
        {
            "partitioned" => "workspace.ledger_audit_rows",
            "partitioned without partitions" => null,
            "inheritance child" => "workspace.ledger_audit_archive",
            _ => "workspace.ledger_audit_all",
        };
        string partitioned = $"""
            ALTER TABLE {Audit} RENAME TO ledger_audit_old;
            CREATE TABLE {Audit} (LIKE workspace.ledger_audit_old) PARTITION BY LIST (action);
            ALTER TABLE {Audit} ENABLE ROW LEVEL SECURITY, FORCE ROW LEVEL SECURITY;
            CREATE POLICY gloaming_tenant ON {Audit} FOR ALL TO PUBLIC
                USING ({Policy}) WITH CHECK ({Policy});
            GRANT SELECT, INSERT, UPDATE, DELETE ON {Audit} TO {proof.Role};
            """;
        await proof.AdminSqlAsync(
            shape switch
            {
                "partitioned without partitions" => partitioned,
                "partitioned" => $"""
                {partitioned}
                CREATE TABLE {relative} PARTITION OF {Audit} DEFAULT;
                INSERT INTO {Audit} SELECT * FROM workspace.ledger_audit_old;
                """,
                "partition" => $"""
                CREATE TABLE {relative} (LIKE {Audit}) PARTITION BY LIST (action);
                ALTER TABLE {relative} ATTACH PARTITION {Audit} DEFAULT;
                """,
                "inheritance parent" => $"""
                CREATE TABLE {relative} (LIKE {Audit});
                ALTER TABLE {Audit} INHERIT {relative};
                """,
                _ => $"""
                CREATE TABLE {relative} () INHERITS ({Audit});
                INSERT INTO {relative} SELECT * FROM ONLY {Audit};
                """,
            } + (relative is null ? "" : $"\nGRANT SELECT ON {relative} TO {proof.Role};"),
            Token
        );

        // No tenant setting: under the policy the runtime login would see no rows.
        if (relative is not null)
        {
            await using var runtime = new NpgsqlConnection(proof.Runtime);
            await runtime.OpenAsync(Token);
            await using var exposed = new NpgsqlCommand(
                $"SELECT count(*) FROM {relative}",
                runtime
            );
            Assert.Equal(4L, await exposed.ExecuteScalarAsync(Token));
        }

        await using var model = Ledger(proof);
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            TenantRowSecurityInventory.VerifyAsync(model, proof.Runtime, Token)
        );
        Assert.Contains(
            $"{Audit}: partitioned tables, partitions and inheritance parents or children are unsupported for tenant row security.",
            failure.Message,
            StringComparison.Ordinal
        );
        Assert.DoesNotContain(Entries, failure.Message, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(Faults))]
    public async Task DeploymentFault_InSchemaOrRole_FailsVerificationNamingTheTableOrRoleAndRule(
        string fault,
        string expected
    )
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
    public async Task TransitiveMembership_InARoleWithAPrivilegedAttribute_FailsVerification(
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
    public async Task TransitiveMembership_InAServerFileOrProgramRole_FailsVerification(
        string privileged
    )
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
    public async Task DatabaseOwnership_DirectOrThroughMembership_FailsVerification(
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
    public async Task SchemaOwnership_WithOrWithoutCreatePrivilege_FailsVerification(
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
    public async Task PolicyOnlyTable_ReadWithAndWithoutATransaction_IsTenantScopedOrRefused()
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
    public async Task ContextWithoutSelectedTables_OnVerification_IsRefusedBeforeConnecting()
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

    // Pool isolation relies on Npgsql's reset-on-close, so a runtime connection string that
    // turns it off is refused before any connection is opened: nothing listens on port 1.
    [Fact]
    public async Task NoResetOnCloseRuntimeConnection_OnVerification_IsRefusedBeforeConnecting()
    {
        const string Unreachable = "Host=127.0.0.1;Port=1;Database=unused";
        await using var model = new UnqualifiedDatabase(
            new DbContextOptionsBuilder<UnqualifiedDatabase>().UseNpgsql(Unreachable).Options
        );
        string runtime = new NpgsqlConnectionStringBuilder(Unreachable)
        {
            NoResetOnClose = true,
        }.ConnectionString;
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            TenantRowSecurityInventory.VerifyAsync(model, runtime, Token)
        );
        Assert.Equal("Use reset-enabled Npgsql connections.", failure.Message);
    }

    [Fact]
    public async Task UnqualifiedMapping_OnVerification_ChecksTheFirstRelationInTheRuntimeSearchPath()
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

    private sealed class ColumnTypesDatabase(DbContextOptions<ColumnTypesDatabase> options)
        : DbContext(options)
    {
        private const string Setting = "consumer.tenant_id";
        internal const string Tables =
            "workspace.\"Varchar Keys\", workspace.text_keys, workspace.uuid_keys";

        internal static ColumnTypesDatabase Create(string connection) =>
            new(new DbContextOptionsBuilder<ColumnTypesDatabase>().UseNpgsql(connection).Options);

        internal static async Task ProvisionAsync(ProofDatabase proof, CancellationToken token)
        {
            await proof.AdminSqlAsync(
                """
                CREATE SCHEMA workspace;
                CREATE COLLATION workspace.case_insensitive
                    (provider = icu, locale = 'und-u-ks-level2', deterministic = false);
                CREATE TABLE workspace."Varchar Keys" (id uuid, "Tenant Key" varchar(200));
                CREATE TABLE workspace.text_keys (id uuid, tenant_key text COLLATE workspace.case_insensitive);
                CREATE TABLE workspace.uuid_keys (id uuid, "Tenant""Id" uuid);
                """,
                token
            );
            await using var database = Create(proof.Admin);
            await TenantRowSecurityInventory.ApplyAsync(database, token);
        }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            var varchar = modelBuilder
                .SharedTypeEntity<LedgerAudit>("Varchar")
                .ToTable("Varchar Keys", "workspace");
            varchar.Property(row => row.TenantKey).HasColumnName("Tenant Key").HasMaxLength(200);
            varchar.WithRlsPolicy(nameof(LedgerAudit.TenantKey));
            var text = modelBuilder
                .SharedTypeEntity<LedgerAudit>("Text")
                .ToTable("text_keys", "workspace");
            text.Property(row => row.TenantKey).HasColumnName("tenant_key");
            text.WithRlsPolicy(nameof(LedgerAudit.TenantKey));
            var uuid = modelBuilder.Entity<LedgerEntry>().ToTable("uuid_keys", "workspace");
            uuid.Property(row => row.Owner).HasColumnName("Tenant\"Id");
            uuid.WithRlsPolicy(nameof(LedgerEntry.Owner));
            modelBuilder.HasRlsSetting(Setting);
        }
    }

    private sealed class UnqualifiedDatabase(DbContextOptions<UnqualifiedDatabase> options)
        : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            var audit = modelBuilder.Entity<LedgerAudit>().ToTable("ledger_audit");
            audit.Property(row => row.TenantKey).HasColumnName("tenant_key");
            audit.WithRlsPolicy(nameof(LedgerAudit.TenantKey));
            modelBuilder.HasRlsSetting(LedgerDatabase.Setting);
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
