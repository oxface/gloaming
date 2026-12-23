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
    public async Task PolicyPredicate_OfADeployedTable_PassesVerificationOnlyOnAnExactMatch()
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

        // Nor does what a session that isn't reset carries over: quoting every identifier, which
        // changes how PostgreSQL renders names and types, and a temporary table named like a
        // catalog.
        await using (
            var kept = NpgsqlDataSource.Create(
                new NpgsqlConnectionStringBuilder(proof.Runtime)
                {
                    NoResetOnClose = true,
                }.ConnectionString
            )
        )
        {
            await using (
                var leave = kept.CreateCommand(
                    """
                    SET quote_all_identifiers = on;
                    CREATE TEMPORARY TABLE pg_class (LIKE pg_catalog.pg_class);
                    """
                )
            )
                await leave.ExecuteNonQueryAsync(Token);

            Assert.Equal(
                3,
                (await TenantRowSecurityInventory.VerifyAsync(model, kept, Token)).Count
            );
        }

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
    public async Task CollationSchema_WithoutUsage_FailsVerificationAndLeavesNoProbeTables()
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

    // The data source's connection string carries no password, so the verifier connects only
    // through the data source. The runtime string pools one connection: a later verification
    // needs the earlier one closed and the data source still alive.
    [Fact]
    public async Task RlsVerification_ThroughADataSourceWithAPasswordProvider_ReportsWhatTheConnectionStringReports()
    {
        await using var proof = await LedgerDatabase.CreateProofAsync(postgres, Token);
        await using var model = Ledger(proof);
        var settings = new NpgsqlConnectionStringBuilder(proof.Runtime);
        string password = settings.Password!;
        settings.Password = null;
        var builder = new NpgsqlDataSourceBuilder(settings.ConnectionString);
        builder.UsePeriodicPasswordProvider(
            (_, _) => ValueTask.FromResult(password),
            TimeSpan.FromHours(1),
            TimeSpan.FromSeconds(1)
        );
        await using var dataSource = builder.Build();
        Assert.Equal(
            2,
            (await TenantRowSecurityInventory.VerifyAsync(model, dataSource, Token)).Count
        );

        // The two faults the verifier reads from the session: a missing privilege, and a role
        // switched when the session starts.
        await proof.AdminSqlAsync(
            $"REVOKE TEMPORARY ON DATABASE {settings.Database} FROM PUBLIC",
            Token
        );
        await AssertSameReportAsync();

        await proof.AdminSqlAsync(
            $"""
            GRANT TEMPORARY ON DATABASE {settings.Database} TO PUBLIC;
            GRANT pg_monitor TO {proof.Role};
            ALTER ROLE {proof.Role} SET role = 'pg_monitor';
            """,
            Token
        );
        dataSource.Clear();
        await using (var pooled = new NpgsqlConnection(proof.Runtime))
            NpgsqlConnection.ClearPool(pooled);

        await AssertSameReportAsync();

        async Task AssertSameReportAsync()
        {
            var expected = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                TenantRowSecurityInventory.VerifyAsync(model, proof.Runtime, Token)
            );
            var actual = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                TenantRowSecurityInventory.VerifyAsync(model, dataSource, Token)
            );
            Assert.Equal(expected.Message, actual.Message);
        }
    }

    // Each row arranges several faults in one database and expects the whole report, so that
    // every fact the rules use is read at least once. RlsRulesTests proves the rules themselves.
    // Don't make two facts of one kind faulty only together: a reader that takes one column for
    // the other would then pass.
    public static TheoryData<string, string[]> Faults =>
        new()
        {
            // Attributes and ownership held directly. A schema owner without CREATE still fails.
            // A table privilege counts through a membership without INHERIT or SET, and a uuid
            // column compared as text, or widened, is not the expected predicate.
            {
                $$"""
                ALTER ROLE {role} BYPASSRLS CREATEROLE REPLICATION;
                ALTER DATABASE {database} OWNER TO {role};
                ALTER SCHEMA workspace OWNER TO {role};
                REVOKE CREATE ON SCHEMA workspace FROM {role};
                ALTER TABLE {{Audit}} OWNER TO {role};
                CREATE ROLE {role}_maintenance NOLOGIN;
                GRANT {role}_maintenance TO {role} WITH INHERIT FALSE, SET FALSE;
                GRANT TRIGGER ON {{Entries}} TO {role}_maintenance;
                ALTER POLICY gloaming_tenant ON {{Entries}}
                    USING ("Owner""Id"::text = NULLIF(current_setting('consumer.tenant_id', true), ''))
                    WITH CHECK ("Owner""Id" = NULLIF(current_setting('consumer.tenant_id', true), '')::uuid OR true);
                """,
                [
                    "role {role}: has BYPASSRLS.",
                    "role {role}: has CREATEROLE.",
                    "role {role}: has REPLICATION.",
                    "role {role}: owns database {database}.",
                    $"{Audit}: runtime role {{role}} owns it or is a member of its owner.",
                    $"{Audit}: runtime role {{role}} holds TRUNCATE, REFERENCES, TRIGGER, which row security does not govern.",
                    "role {role}: owns schema workspace.",
                    $"{Entries}: runtime role {{role}} holds TRIGGER, which row security does not govern.",
                    $"{Entries}: policy gloaming_tenant USING ((\"Owner\"\"Id\")::text = NULLIF(current_setting('consumer.tenant_id'::text, true), ''::text)) is not the uuid predicate on column \"Owner\"\"Id\" for setting 'consumer.tenant_id'.",
                    $"{Entries}: policy gloaming_tenant WITH CHECK ((\"Owner\"\"Id\" = (NULLIF(current_setting('consumer.tenant_id'::text, true), ''::text))::uuid) OR true) is not the uuid predicate on column \"Owner\"\"Id\" for setting 'consumer.tenant_id'.",
                ]
            },
            // Membership counts through a group, whatever INHERIT and SET it grants.
            {
                $$"""
                CREATE ROLE {role}_privileged NOLOGIN SUPERUSER BYPASSRLS CREATEROLE REPLICATION;
                CREATE ROLE {role}_db_owner NOLOGIN;
                CREATE ROLE {role}_schema_owner NOLOGIN;
                CREATE ROLE {role}_table_owner NOLOGIN;
                CREATE ROLE {role}_group NOLOGIN;
                GRANT {role}_privileged, pg_execute_server_program, pg_read_server_files,
                    pg_write_server_files, {role}_db_owner, {role}_schema_owner,
                    {role}_table_owner TO {role}_group;
                GRANT {role}_group TO {role} WITH INHERIT FALSE, SET FALSE;
                ALTER TABLE {{Entries}} OWNER TO {role}_table_owner;
                ALTER SCHEMA workspace OWNER TO {role}_schema_owner;
                ALTER DATABASE {database} OWNER TO {role}_db_owner;
                ALTER ROLE {role} SET {{LedgerDatabase.Setting}} = 'unsafe-default';
                ALTER POLICY gloaming_tenant ON {{Audit}}
                    USING (tenant_key COLLATE "POSIX" = NULLIF(current_setting('consumer.tenant_id', true), ''))
                    WITH CHECK (action COLLATE "C" = NULLIF(current_setting('consumer.tenant_id', true), ''));
                """,
                [
                    "role {role}: is a member of privileged role pg_execute_server_program (is a server file or program role).",
                    "role {role}: is a member of privileged role pg_read_server_files (is a server file or program role).",
                    "role {role}: is a member of privileged role pg_write_server_files (is a server file or program role).",
                    "role {role}: is a member of privileged role {role}_privileged (has BYPASSRLS).",
                    "role {role}: is a member of privileged role {role}_privileged (has CREATEROLE).",
                    "role {role}: is a member of privileged role {role}_privileged (has REPLICATION).",
                    "role {role}: is a member of privileged role {role}_privileged (is a superuser).",
                    "role {role}: is a member of the owner role {role}_db_owner of database {database}.",
                    $"role {{role}}: setting '{LedgerDatabase.Setting}' has a non-empty baseline.",
                    $"{Audit}: runtime role {{role}} holds TRUNCATE, REFERENCES, TRIGGER, which row security does not govern.",
                    "role {role}: is a member of the owner role {role}_schema_owner of schema workspace.",
                    $"{Entries}: runtime role {{role}} owns it or is a member of its owner.",
                    $"{Entries}: runtime role {{role}} holds TRUNCATE, REFERENCES, TRIGGER, which row security does not govern.",
                    $"{Audit}: policy gloaming_tenant USING ((tenant_key COLLATE \"POSIX\") = NULLIF(current_setting('consumer.tenant_id'::text, true), ''::text)) is not the text predicate on column tenant_key for setting 'consumer.tenant_id'.",
                    $"{Audit}: policy gloaming_tenant WITH CHECK ((action COLLATE \"C\") = NULLIF(current_setting('consumer.tenant_id'::text, true), ''::text)) is not the text predicate on column tenant_key for setting 'consumer.tenant_id'.",
                ]
            },
            // A superuser appears to be a member of every role: only its attribute is reported
            // for the login, the database and the schema. A predicate without COLLATE "C", or on
            // another setting, is not the expected one, and neither is a policy for one role.
            {
                $$"""
                ALTER ROLE {role} SUPERUSER;
                ALTER TABLE {{Audit}} NO FORCE ROW LEVEL SECURITY;
                ALTER TABLE {{Entries}} DISABLE ROW LEVEL SECURITY;
                ALTER POLICY gloaming_tenant ON {{Audit}} TO {role}
                    USING (tenant_key = NULLIF(current_setting('consumer.tenant_id', true), ''))
                    WITH CHECK (tenant_key COLLATE "C" = NULLIF(current_setting('consumer.other', true), ''));
                """,
                [
                    "role {role}: is a superuser.",
                    $"{Audit}: FORCE ROW LEVEL SECURITY is not set.",
                    $"{Audit}: runtime role {{role}} owns it or is a member of its owner.",
                    "role {role}: has CREATE on schema workspace.",
                    $"{Audit}: policy gloaming_tenant must be permissive FOR ALL TO PUBLIC.",
                    $"{Entries}: ROW LEVEL SECURITY is not enabled.",
                    $"{Entries}: runtime role {{role}} owns it or is a member of its owner.",
                    $"{Audit}: policy gloaming_tenant USING (tenant_key = NULLIF(current_setting('consumer.tenant_id'::text, true), ''::text)) is not the text predicate on column tenant_key for setting 'consumer.tenant_id'.",
                    $"{Audit}: policy gloaming_tenant WITH CHECK ((tenant_key COLLATE \"C\") = NULLIF(current_setting('consumer.other'::text, true), ''::text)) is not the text predicate on column tenant_key for setting 'consumer.tenant_id'.",
                ]
            },
            // Row security governs none of TRUNCATE, REFERENCES and TRIGGER, whether granted to
            // PUBLIC, on one column or to the login. The column types are read too: a
            // fixed-width text column is refused.
            {
                $$"""
                GRANT CREATE ON SCHEMA workspace TO {role};
                GRANT TRUNCATE ON {{Audit}} TO PUBLIC;
                GRANT REFERENCES (action) ON {{Audit}} TO {role};
                GRANT TRIGGER ON {{Entries}} TO {role};
                DROP POLICY gloaming_tenant ON {{Audit}};
                ALTER TABLE {{Audit}} ALTER COLUMN tenant_key TYPE character(200);
                ALTER TABLE {{Entries}} RENAME COLUMN "Owner""Id" TO other_id;
                """,
                [
                    $"{Audit}: runtime role {{role}} holds TRUNCATE, REFERENCES, which row security does not govern.",
                    "role {role}: has CREATE on schema workspace.",
                    $"{Audit}: policy column tenant_key has unexpected type character; expected text or character varying.",
                    $"{Audit}: policy gloaming_tenant is missing.",
                    $"{Entries}: runtime role {{role}} holds TRIGGER, which row security does not govern.",
                    $"{Entries}: policy column \"Owner\"\"Id\" is missing.",
                ]
            },
            // What a policy says: its command and roles, the operator it depends on, its clauses
            // and its neighbours.
            {
                $"""
                CREATE OPERATOR workspace.=== (
                    FUNCTION = pg_catalog.texteq, LEFTARG = text, RIGHTARG = text);
                DROP POLICY gloaming_tenant ON {Audit};
                CREATE POLICY gloaming_tenant ON {Audit} AS RESTRICTIVE FOR ALL TO PUBLIC
                    USING (tenant_key COLLATE "C" OPERATOR(workspace.===)
                        NULLIF(current_setting('consumer.tenant_id', true), ''));
                CREATE POLICY gloaming_tenant_exempt ON {Audit} FOR ALL TO PUBLIC
                    USING (true) WITH CHECK (true);
                ALTER POLICY gloaming_tenant ON {Entries} WITH CHECK (false);
                CREATE POLICY wide ON {Entries} FOR SELECT USING (true);
                """,
                [
                    $"{Audit}: policy gloaming_tenant must be permissive FOR ALL TO PUBLIC.",
                    $"{Audit}: policy gloaming_tenant depends on an unexpected operator.",
                    $"{Audit}: extra permissive policy gloaming_tenant_exempt widens access.",
                    $"{Entries}: extra permissive policy wide widens access.",
                    $"{Audit}: policy gloaming_tenant USING ((tenant_key COLLATE \"C\") OPERATOR(workspace.===) NULLIF(current_setting('consumer.tenant_id'::text, true), ''::text)) is not the text predicate on column tenant_key for setting 'consumer.tenant_id'.",
                    $"{Audit}: policy gloaming_tenant WITH CHECK (none) is not the text predicate on column tenant_key for setting 'consumer.tenant_id'.",
                    $"{Entries}: policy gloaming_tenant WITH CHECK false is not the uuid predicate on column \"Owner\"\"Id\" for setting 'consumer.tenant_id'.",
                ]
            },
            // Missing objects, a supported column type that isn't the model's, and a login whose
            // session switches to another role.
            {
                $$"""
                CREATE ROLE {role}_switched NOLOGIN;
                GRANT {role}_switched TO {role};
                ALTER ROLE {role} SET role = '{role}_switched';
                DROP TABLE {{Audit}};
                DROP POLICY gloaming_tenant ON {{Entries}};
                ALTER TABLE {{Entries}} ALTER COLUMN "Owner""Id" TYPE text;
                """,
                [
                    "role {role}_switched: the session authenticated as {role} and switched to it; remove the SET ROLE or SET SESSION AUTHORIZATION, or reset the pooled connection.",
                    $"{Audit}: table not found.",
                    $"{Entries}: policy column \"Owner\"\"Id\" has unexpected type text; expected uuid.",
                    $"{Entries}: policy gloaming_tenant is missing.",
                ]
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
    public async Task SelectedTable_InAPartitionOrInheritanceTree_FailsVerification(string shape)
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
        string[] expected
    )
    {
        await using var proof = await LedgerDatabase.CreateProofAsync(postgres, Token);
        string database = new NpgsqlConnectionStringBuilder(proof.Admin).Database!;
        await proof.AdminSqlAsync(Named(fault), Token);
        await using var model = Ledger(proof);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            TenantRowSecurityInventory.VerifyAsync(model, proof.Runtime, Token)
        );

        Assert.Equal(
            "PostgreSQL tenant row security verification failed:"
                + string.Concat(expected.Select(violation => "\n- " + Named(violation))),
            failure.Message
        );

        string Named(string text) =>
            text.Replace("{role}", proof.Role, StringComparison.Ordinal)
                .Replace("{database}", database, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PolicyOnlyTable_OnRead_IsTenantScopedInATransactionAndRejectedOutsideOne()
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
    public async Task ContextWithoutSelectedTables_OnVerification_IsRejectedBeforeConnecting()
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

    // The verifier doesn't know the RLS scope, and transaction scope needs no reset on close.
    [Fact]
    public async Task NoResetOnCloseRuntimeConnection_OnVerification_IsAccepted()
    {
        await using var proof = await LedgerDatabase.CreateProofAsync(postgres, Token);
        string runtime = new NpgsqlConnectionStringBuilder(proof.Runtime)
        {
            NoResetOnClose = true,
            SearchPath = "workspace",
        }.ConnectionString;
        await using var model = new UnqualifiedDatabase(
            new DbContextOptionsBuilder<UnqualifiedDatabase>().UseNpgsql(runtime).Options
        );

        Assert.Equal(
            Audit,
            Assert.Single(await TenantRowSecurityInventory.VerifyAsync(model, runtime, Token)).Table
        );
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
