using System.Collections.Concurrent;
using System.Diagnostics;
using Gloaming.Persistence.EntityFrameworkCore;
using Gloaming.Persistence.EntityFrameworkCore.Postgres;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;

namespace Gloaming.Persistence.Postgres.Tests;

// Policy deployment from the model: ApplyAsync after the schema exists, then the verifier.
public sealed class ApplyTests(PostgreSqlFixture postgres)
{
    private const string Notes = DeploymentDatabase.NotesTable;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Policies_OfEverySelectedTable_AreAppliedAndPassVerification()
    {
        await using var proof = await DeploymentDatabase.CreateProofAsync(postgres, Token);
        await using var deployment = DeploymentDatabase.First(proof.Admin);
        Assert.Equal(DeploymentDatabase.Unprotected, await CatalogAsync(proof));

        await TenantRowSecurityInventory.ApplyAsync(deployment, Token);

        Assert.Equal(DeploymentDatabase.Protected, await CatalogAsync(proof));
        var tables = await TenantRowSecurityInventory.VerifyAsync(deployment, proof.Runtime, Token);
        Assert.Equal(
            [
                ("public.plain_notes", "tenant_key", ""),
                ("workspace.\"Deployed {Notes}\"", "Tenant Key", ""),
                ("workspace.accounts", "tenant_id", DeploymentDatabase.LaneRole),
                ("workspace.history", "tenant_key", ""),
            ],
            tables
                .Select(table => (table.Table, table.Column, string.Join(',', table.ExemptRoles)))
                .Order()
        );

        // One row per tenant table under Alpha; the NULL history row and the other tenant's
        // rows stay hidden, and the unselected settings table keeps its own policy.
        Assert.Equal("1 1 1 1 2", await RuntimeCountsAsync(proof, DeploymentDatabase.Alpha));
        Assert.Equal("0 0 0 0 2", await RuntimeCountsAsync(proof, null));
    }

    // The script is a deployment artefact: a plain command on a connection Gloaming never sees
    // leaves the same catalog as ApplyAsync, and the verifier accepts it.
    [Fact]
    public async Task ApplyScript_ExecutedByAPlainCommand_PassesVerification()
    {
        await using var proof = await DeploymentDatabase.CreateProofAsync(postgres, Token);
        await using var deployment = DeploymentDatabase.First(proof.Admin);
        string script = TenantRowSecurityInventory.GenerateApplyScript(deployment);

        await using (var connection = new NpgsqlConnection(proof.Admin))
        {
            await connection.OpenAsync(Token);
            await using var command = new NpgsqlCommand(script, connection);
            await command.ExecuteNonQueryAsync(Token);
        }

        Assert.Equal(DeploymentDatabase.Protected, await CatalogAsync(proof));
        Assert.Equal(
            4,
            (await TenantRowSecurityInventory.VerifyAsync(deployment, proof.Runtime, Token)).Count
        );
    }

    // Npgsql's own trace of the commands ApplyAsync sends, so a second rendering of the
    // deployment can't differ from the script a consumer reviews.
    [Fact]
    public async Task ApplyScript_ComparedWithWhatApplyAsyncExecutes_IsTheSameText()
    {
        await using var proof = await DeploymentDatabase.CreateProofAsync(postgres, Token);
        await using var deployment = DeploymentDatabase.First(proof.Admin);
        using var trace = new Activity("apply").Start();
        var executed = new ConcurrentQueue<string?>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Npgsql",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) =>
                ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                if (activity.TraceId == trace.TraceId)
                    executed.Enqueue(activity.GetTagItem("db.query.text") as string);
            },
        };
        ActivitySource.AddActivityListener(listener);

        await TenantRowSecurityInventory.ApplyAsync(deployment, Token);

        Assert.Equal(
            [TenantRowSecurityInventory.GenerateApplyScript(deployment)],
            executed.Where(text => text?.Contains("POLICY", StringComparison.Ordinal) == true)
        );
    }

    [Fact]
    public async Task Policies_AppliedASecondTime_AreUnchanged()
    {
        await using var proof = await DeploymentDatabase.CreateProofAsync(postgres, Token);
        await using var deployment = DeploymentDatabase.First(proof.Admin);
        await TenantRowSecurityInventory.ApplyAsync(deployment, Token);
        string applied = await CatalogAsync(proof);

        await TenantRowSecurityInventory.ApplyAsync(deployment, Token);

        Assert.Equal(applied, await CatalogAsync(proof));
        Assert.Equal(DeploymentDatabase.Protected, applied);
        Assert.Equal(
            4,
            (await TenantRowSecurityInventory.VerifyAsync(deployment, proof.Runtime, Token)).Count
        );
    }

    // The reserved policies are rebuilt from the model whatever state they drifted into; the
    // consumer's own policies on a selected table stay.
    [Fact]
    public async Task DriftedPolicies_OnReapply_AreReplacedAndConsumerPoliciesAreKept()
    {
        await using var proof = await DeploymentDatabase.CreateProofAsync(postgres, Token);
        await using var deployment = DeploymentDatabase.First(proof.Admin);
        await TenantRowSecurityInventory.ApplyAsync(deployment, Token);
        await proof.AdminSqlAsync(
            $"""
            ALTER POLICY gloaming_tenant ON {Notes} USING (true) WITH CHECK (true);
            DROP POLICY gloaming_tenant_exempt ON workspace.accounts;
            ALTER TABLE workspace.history NO FORCE ROW LEVEL SECURITY;
            CREATE POLICY gloaming_tenant_exempt ON workspace.history FOR ALL TO PUBLIC
                USING (true) WITH CHECK (true);
            DROP POLICY gloaming_tenant ON plain_notes;
            ALTER TABLE plain_notes DISABLE ROW LEVEL SECURITY;
            CREATE POLICY consumer_review ON {Notes} AS RESTRICTIVE FOR UPDATE TO PUBLIC
                USING (body <> 'locked');
            """,
            Token
        );
        Assert.Equal(
            [
                "workspace.accounts: policy gloaming_tenant_exempt is missing.",
                "workspace.history: FORCE ROW LEVEL SECURITY is not set.",
                "workspace.history: extra permissive policy gloaming_tenant_exempt widens access.",
                "public.plain_notes: ROW LEVEL SECURITY is not enabled.",
                "public.plain_notes: policy gloaming_tenant is missing.",
                "workspace.\"Deployed {Notes}\": policy gloaming_tenant USING true is not the text predicate on column \"Tenant Key\" for setting 'consumer.tenant_id'.",
                "workspace.\"Deployed {Notes}\": policy gloaming_tenant WITH CHECK true is not the text predicate on column \"Tenant Key\" for setting 'consumer.tenant_id'.",
            ],
            await ProofDatabase.ViolationsAsync(deployment, proof.Runtime, Token)
        );

        // The refusal names every table to repair, not only the first.
        var drifted = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            TenantRowSecurityInventory.VerifyAsync(deployment, proof.Runtime, Token)
        );
        Assert.All(
            ["workspace.accounts", "workspace.history", "public.plain_notes", Notes],
            table => Assert.Contains(table, drifted.Message, StringComparison.Ordinal)
        );

        await TenantRowSecurityInventory.ApplyAsync(deployment, Token);

        Assert.Equal(
            DeploymentDatabase.Protected.Replace(
                $"{Notes} gloaming_tenant ",
                $"{Notes} consumer_review w restrictive to public using (body <> 'locked'::text) check -\n{Notes} gloaming_tenant ",
                StringComparison.Ordinal
            ),
            await CatalogAsync(proof)
        );
        var tables = await TenantRowSecurityInventory.VerifyAsync(deployment, proof.Runtime, Token);
        Assert.Equal(
            ["consumer_review"],
            tables.Single(table => table.Table == Notes).RestrictivePolicies
        );
    }

    // A model change moves the policy of each selected table on the next run. A table the model
    // stops selecting keeps its policies: the consumer's own migration removes them.
    [Fact]
    public async Task Policies_AfterAModelChange_AreReplacedOnEachSelectedTable()
    {
        await using var proof = await DeploymentDatabase.CreateProofAsync(postgres, Token);
        await using (var first = DeploymentDatabase.First(proof.Admin))
            await TenantRowSecurityInventory.ApplyAsync(first, Token);

        await using var second = DeploymentDatabase.Second(proof.Admin);
        await TenantRowSecurityInventory.ApplyAsync(second, Token);

        string catalog = await CatalogAsync(proof);
        Assert.Contains(
            "workspace.\"Deployed {Notes}\" gloaming_tenant * permissive to public using"
                + " ((owner_key COLLATE \"C\") = NULLIF(current_setting('consumer.tenant_id'::text, true), ''::text))",
            catalog,
            StringComparison.Ordinal
        );
        Assert.Contains(
            $"workspace.accounts gloaming_tenant_exempt * permissive to {DeploymentDatabase.AuditorRole},{DeploymentDatabase.LaneRole} using true check true",
            catalog,
            StringComparison.Ordinal
        );
        Assert.Contains(
            "workspace.history gloaming_tenant * permissive",
            catalog,
            StringComparison.Ordinal
        );
        var tables = await TenantRowSecurityInventory.VerifyAsync(second, proof.Runtime, Token);
        Assert.Equal(
            ["public.plain_notes", "workspace.\"Deployed {Notes}\"", "workspace.accounts"],
            tables.Select(table => table.Table).Order()
        );
    }

    [Fact]
    public async Task PolicyChanges_InTheContextsTransaction_FollowItsCommitOrRollback()
    {
        await using var proof = await DeploymentDatabase.CreateProofAsync(postgres, Token);
        await using var deployment = DeploymentDatabase.First(proof.Admin);
        await using (var transaction = await deployment.Database.BeginTransactionAsync(Token))
        {
            await TenantRowSecurityInventory.ApplyAsync(deployment, Token);
            await transaction.RollbackAsync(Token);
        }

        Assert.Equal(DeploymentDatabase.Unprotected, await CatalogAsync(proof));
        await using (var transaction = await deployment.Database.BeginTransactionAsync(Token))
        {
            await TenantRowSecurityInventory.ApplyAsync(deployment, Token);
            await transaction.CommitAsync(Token);
        }

        Assert.Equal(DeploymentDatabase.Protected, await CatalogAsync(proof));
    }

    // Tables are applied in model order in one transaction, so a refusal after the first table
    // leaves every table unchanged.
    [Fact]
    public async Task PolicyDeployment_WithARefusedStatement_LeavesEveryTableUnchanged()
    {
        await using var proof = await DeploymentDatabase.CreateProofAsync(postgres, Token);
        await using var deployment = DeploymentDatabase.WithMissingRole(proof.Admin);

        var failure = await Assert.ThrowsAsync<PostgresException>(() =>
            TenantRowSecurityInventory.ApplyAsync(deployment, Token)
        );

        Assert.Equal(PostgresErrorCodes.UndefinedObject, failure.SqlState);
        Assert.Equal(DeploymentDatabase.Unprotected, await CatalogAsync(proof));
    }

    // PostgreSQL refuses to retype a column a policy uses, so a migration that retypes one drops
    // the policy first; the next run creates it again. Migrations replay before the first run on
    // a fresh database, where the policy doesn't exist yet, so the README recipe drops it only if
    // it exists. Once deployed, RLS stays enabled and forced while the policy is gone.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PolicyColumn_RetypedAfterDroppingAnyPolicy_IsProtectedByTheNextDeployment(
        bool deployed
    )
    {
        await using var proof = await DeploymentDatabase.CreateProofAsync(postgres, Token);
        await using var deployment = DeploymentDatabase.First(proof.Admin);
        if (deployed)
        {
            await TenantRowSecurityInventory.ApplyAsync(deployment, Token);
            var refused = await Assert.ThrowsAsync<PostgresException>(() =>
                proof.AdminSqlAsync(
                    "ALTER TABLE workspace.history ALTER COLUMN tenant_key TYPE varchar(300)",
                    Token
                )
            );
            Assert.Equal(PostgresErrorCodes.FeatureNotSupported, refused.SqlState);
        }

        await proof.AdminSqlAsync(
            """
            DROP POLICY IF EXISTS gloaming_tenant ON workspace.history;
            ALTER TABLE workspace.history ALTER COLUMN tenant_key TYPE varchar(300);
            """,
            Token
        );

        Assert.Equal(
            Without(
                deployed ? DeploymentDatabase.Protected : DeploymentDatabase.Unprotected,
                "workspace.history gloaming_tenant "
            ),
            await CatalogAsync(proof)
        );
        await TenantRowSecurityInventory.ApplyAsync(deployment, Token);

        Assert.Equal(DeploymentDatabase.Protected, await CatalogAsync(proof));
        Assert.Equal(
            4,
            (await TenantRowSecurityInventory.VerifyAsync(deployment, proof.Runtime, Token)).Count
        );
    }

    // The README's cleanup for a table the model stops selecting replays on a fresh database,
    // where the table never had policies, and removes the policies a deployment created.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeselectionCleanup_WithOrWithoutDeployedPolicies_LeavesTheTableWithoutRls(
        bool deployed
    )
    {
        await using var proof = await DeploymentDatabase.CreateProofAsync(postgres, Token);
        if (deployed)
            await using (var first = DeploymentDatabase.First(proof.Admin))
                await TenantRowSecurityInventory.ApplyAsync(first, Token);

        await proof.AdminSqlAsync(
            """
            DROP POLICY IF EXISTS gloaming_tenant_exempt ON workspace.history;
            DROP POLICY IF EXISTS gloaming_tenant ON workspace.history;
            ALTER TABLE workspace.history NO FORCE ROW LEVEL SECURITY;
            ALTER TABLE workspace.history DISABLE ROW LEVEL SECURITY;
            """,
            Token
        );
        await using var second = DeploymentDatabase.Second(proof.Admin);
        await TenantRowSecurityInventory.ApplyAsync(second, Token);

        string catalog = await CatalogAsync(proof);
        Assert.Contains(
            "workspace.history rls=false force=false",
            catalog,
            StringComparison.Ordinal
        );
        Assert.DoesNotContain("workspace.history gloaming_", catalog, StringComparison.Ordinal);
        Assert.Equal(
            3,
            (await TenantRowSecurityInventory.VerifyAsync(second, proof.Runtime, Token)).Count
        );
    }

    [Fact]
    public async Task PolicyDeployment_ForAContextWithoutSelectedTables_ChangesNothing()
    {
        await using var proof = await DeploymentDatabase.CreateProofAsync(postgres, Token);
        await using var unselected = new UnselectedDatabase(
            new DbContextOptionsBuilder<UnselectedDatabase>().UseNpgsql(proof.Admin).Options
        );

        Assert.Empty(TenantRowSecurityInventory.GenerateApplyScript(unselected));
        await TenantRowSecurityInventory.ApplyAsync(unselected, Token);

        Assert.Equal(DeploymentDatabase.Unprotected, await CatalogAsync(proof));
    }

    // A catalog rendering without the lines that start with the given prefix.
    private static string Without(string catalog, string prefix) =>
        string.Join(
            '\n',
            catalog
                .ReplaceLineEndings("\n")
                .Split('\n')
                .Where(line => !line.StartsWith(prefix, StringComparison.Ordinal))
        );

    // ApplyAsync sets no timeout of its own: its command inherits the connection string's Command
    // Timeout (30 s by default), not EF's, here 1 s (ADR 0050's ADO.NET convention).
    [Fact]
    public async Task EfCommandTimeout_WhenDeployingPolicies_IsNotApplied()
    {
        await using var proof = await DeploymentDatabase.CreateProofAsync(postgres, Token);
        await using var deployment = DeploymentDatabase.First(proof.Admin);
        deployment.Database.SetCommandTimeout(1);
        await using var holder = new NpgsqlConnection(proof.Admin);
        await holder.OpenAsync(Token);
        await using var transaction = await holder.BeginTransactionAsync(Token);
        await using (var exclusive = new NpgsqlCommand($"LOCK TABLE {Notes}", holder, transaction))
            await exclusive.ExecuteNonQueryAsync(Token);

        var apply = TenantRowSecurityInventory.ApplyAsync(deployment, Token);
        await WaitLockedAsync(proof.Admin);
        await Task.Delay(TimeSpan.FromSeconds(2), Token);
        await transaction.CommitAsync(Token);
        await apply;

        Assert.Equal(DeploymentDatabase.Protected, await CatalogAsync(proof));
    }

    // The other half of the same rule: a connection string's Command Timeout does end a
    // deployment command that waits.
    [Fact]
    public async Task ConnectionStringCommandTimeout_WhenDeployingPolicies_IsApplied()
    {
        await using var proof = await DeploymentDatabase.CreateProofAsync(postgres, Token);
        string admin = new NpgsqlConnectionStringBuilder(proof.Admin)
        {
            CommandTimeout = 1,
        }.ConnectionString;
        try
        {
            await using var deployment = DeploymentDatabase.First(admin);
            await using var holder = new NpgsqlConnection(proof.Admin);
            await holder.OpenAsync(Token);
            await using var transaction = await holder.BeginTransactionAsync(Token);
            await using (
                var exclusive = new NpgsqlCommand($"LOCK TABLE {Notes}", holder, transaction)
            )
                await exclusive.ExecuteNonQueryAsync(Token);

            var failure = await Assert.ThrowsAsync<NpgsqlException>(() =>
                TenantRowSecurityInventory
                    .ApplyAsync(deployment, Token)
                    .WaitAsync(TimeSpan.FromSeconds(15), Token)
            );
            Assert.IsType<TimeoutException>(failure.InnerException);
        }
        finally
        {
            using var pool = new NpgsqlConnection(admin);
            NpgsqlConnection.ClearPool(pool);
        }
    }

    // Waits until a session of the proof database waits for a lock.
    private static async Task WaitLockedAsync(string connection)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        await using var observer = new NpgsqlConnection(connection);
        await observer.OpenAsync(deadline.Token);
        await using var query = new NpgsqlCommand(
            "SELECT EXISTS(SELECT 1 FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock')",
            observer
        );
        while (!(bool)(await query.ExecuteScalarAsync(deadline.Token))!)
            await Task.Delay(20, deadline.Token);
    }

    // Every table and policy in the proof's schemas, as the server renders them; a missing
    // clause renders as "-".
    internal static Task<string> CatalogAsync(ProofDatabase proof) =>
        proof.AdminScalarAsync<string>(
            """
            SELECT string_agg(line, E'\n' ORDER BY line COLLATE "C")
            FROM (
                SELECT format('%s rls=%s force=%s', c.oid::regclass, c.relrowsecurity::text,
                    c.relforcerowsecurity::text) AS line
                FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
                WHERE n.nspname IN ('workspace', 'public') AND c.relkind = 'r'
                UNION ALL
                SELECT format('%s %s %s %s to %s using %s check %s', c.oid::regclass, p.polname,
                    p.polcmd, CASE WHEN p.polpermissive THEN 'permissive' ELSE 'restrictive' END,
                    (SELECT string_agg(CASE WHEN role = 0 THEN 'public'
                        ELSE pg_get_userbyid(role)::text END, ',' ORDER BY 1)
                        FROM unnest(p.polroles) AS role),
                    coalesce(pg_get_expr(p.polqual, p.polrelid), '-'),
                    coalesce(pg_get_expr(p.polwithcheck, p.polrelid), '-'))
                FROM pg_policy p JOIN pg_class c ON c.oid = p.polrelid
                JOIN pg_namespace n ON n.oid = c.relnamespace
                WHERE n.nspname IN ('workspace', 'public')
            ) AS catalog
            """,
            Token
        );

    // Row counts the runtime login sees in notes, accounts, history, plain notes and settings.
    private static async Task<string> RuntimeCountsAsync(ProofDatabase proof, Guid? tenant)
    {
        await using var connection = new NpgsqlConnection(proof.Runtime);
        await connection.OpenAsync(Token);
        await using var transaction = await connection.BeginTransactionAsync(Token);
        await using (
            var setup = new NpgsqlCommand(
                $"SELECT set_config('{DeploymentDatabase.Setting}', @tenant, true)",
                connection,
                transaction
            )
        )
        {
            setup.Parameters.AddWithValue("tenant", tenant?.ToString("D") ?? "");
            await setup.ExecuteNonQueryAsync(Token);
        }

        await using var command = new NpgsqlCommand(
            $"""
            SELECT concat_ws(' ', (SELECT count(*) FROM {Notes}),
                (SELECT count(*) FROM workspace.accounts), (SELECT count(*) FROM workspace.history),
                (SELECT count(*) FROM plain_notes), (SELECT count(*) FROM workspace.settings));
            """,
            connection,
            transaction
        );
        return (string)(await command.ExecuteScalarAsync(Token))!;
    }

    private sealed class UnselectedDatabase(DbContextOptions<UnselectedDatabase> options)
        : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.Entity<DeployedSetting>().ToTable("settings", "workspace");
    }
}

// A consumer whose model versions select different tables, columns and exempt roles over one
// schema. The provisioning lane creates the schema once with EnsureCreated, as migrations would.
internal abstract class DeploymentDatabase(DbContextOptions options) : DbContext(options)
{
    internal const string Setting = "consumer.tenant_id";

    // Roles are cluster-wide; only this database uses these. See CreateExemptRolesAsync.
    internal const string NotesTable = "workspace.\"Deployed {Notes}\"";
    internal const string LaneRole = "apply_lane";
    internal const string AuditorRole = "apply_auditor";
    internal const string MissingRole = "apply_missing";
    internal static readonly Guid Alpha = Guid.Parse("3c5e7a91-2b4d-4f6a-8c0e-1a3b5c7d9e0f");
    internal static readonly Guid Beta = Guid.Parse("9e8d7c6b-5a49-4382-9170-6f5e4d3c2b1a");

    internal const string Unprotected = """
        plain_notes rls=false force=false
        workspace."Deployed {Notes}" rls=false force=false
        workspace.accounts rls=false force=false
        workspace.history rls=false force=false
        workspace.settings consumer_settings r permissive to public using true check -
        workspace.settings rls=true force=false
        """;

    internal const string Protected = """
        plain_notes gloaming_tenant * permissive to public using ((tenant_key COLLATE "C") = NULLIF(current_setting('consumer.tenant_id'::text, true), ''::text)) check ((tenant_key COLLATE "C") = NULLIF(current_setting('consumer.tenant_id'::text, true), ''::text))
        plain_notes rls=true force=true
        workspace."Deployed {Notes}" gloaming_tenant * permissive to public using (("Tenant Key" COLLATE "C") = NULLIF(current_setting('consumer.tenant_id'::text, true), ''::text)) check (("Tenant Key" COLLATE "C") = NULLIF(current_setting('consumer.tenant_id'::text, true), ''::text))
        workspace."Deployed {Notes}" rls=true force=true
        workspace.accounts gloaming_tenant * permissive to public using (tenant_id = (NULLIF(current_setting('consumer.tenant_id'::text, true), ''::text))::uuid) check (tenant_id = (NULLIF(current_setting('consumer.tenant_id'::text, true), ''::text))::uuid)
        workspace.accounts gloaming_tenant_exempt * permissive to apply_lane using true check true
        workspace.accounts rls=true force=true
        workspace.history gloaming_tenant * permissive to public using (((tenant_key)::text COLLATE "C") = NULLIF(current_setting('consumer.tenant_id'::text, true), ''::text)) check (((tenant_key)::text COLLATE "C") = NULLIF(current_setting('consumer.tenant_id'::text, true), ''::text))
        workspace.history rls=true force=true
        workspace.settings consumer_settings r permissive to public using true check -
        workspace.settings rls=true force=false
        """;

    internal const string Tables =
        "workspace.\"Deployed {Notes}\", workspace.accounts, workspace.history, workspace.settings, public.plain_notes";

    private protected abstract int Version { get; }

    // The ownership key is never read: deployment contexts run no tenant query.
    internal string RequiredTenant { get; } = "";

    internal static DeploymentDatabase First(string connection) =>
        new FirstVersion(new DbContextOptionsBuilder<FirstVersion>().UseNpgsql(connection).Options);

    internal static DeploymentDatabase First(
        string connection,
        IInterceptor interceptor,
        bool retrying = false
    ) =>
        new FirstVersion(
            new DbContextOptionsBuilder<FirstVersion>()
                .UseNpgsql(connection, npgsql =>
                {
                    if (retrying)
                        npgsql.EnableRetryOnFailure(2, TimeSpan.Zero, null);
                })
                .AddInterceptors(interceptor)
                .Options
        );

    internal static DeploymentDatabase Second(string connection) =>
        new SecondVersion(
            new DbContextOptionsBuilder<SecondVersion>().UseNpgsql(connection).Options
        );

    internal static DeploymentDatabase WithMissingRole(string connection) =>
        new MissingRoleVersion(
            new DbContextOptionsBuilder<MissingRoleVersion>().UseNpgsql(connection).Options
        );

    // The first version selects notes by "Tenant Key", accounts with the lane's exempt role, the
    // policy-only history and plain notes. The second moves the notes policy to owner_key,
    // replaces the exempt role and stops selecting history. Settings is global in every version.
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        var notes = modelBuilder.Entity<DeployedNote>();
        notes.ToTable("Deployed {Notes}", "workspace");
        notes.Property(row => row.Id).HasColumnName("id").ValueGeneratedNever();
        notes.Property(row => row.TenantKey).HasColumnName("Tenant Key");
        notes.Property(row => row.OwnerKey).HasColumnName("owner_key");
        notes.Property(row => row.Body).HasColumnName("body");
        if (Version == 2)
            notes
                .HasTenantOwnership(row => row.OwnerKey, () => RequiredTenant, "TenantScope")
                .WithRls();
        else
            notes
                .HasTenantOwnership(row => row.TenantKey, () => RequiredTenant, "TenantScope")
                .WithRls();

        modelBuilder.HasRlsSetting(Setting);
        var accounts = modelBuilder.Entity<DeployedAccount>();
        accounts.ToTable("accounts", "workspace");
        accounts.Property(row => row.Id).HasColumnName("id").ValueGeneratedNever();
        accounts.Property(row => row.TenantId).HasColumnName("tenant_id");
        accounts.WithRlsPolicy(
            nameof(DeployedAccount.TenantId),
            Version switch
            {
                1 => [LaneRole],
                2 => [AuditorRole, LaneRole],
                _ => [MissingRole],
            }
        );

        var history = modelBuilder.Entity<DeployedHistory>();
        history.ToTable("history", "workspace");
        history.Property(row => row.Id).HasColumnName("id").ValueGeneratedNever();
        history.Property(row => row.TenantKey).HasColumnName("tenant_key").HasMaxLength(200);
        if (Version != 2)
            history.WithRlsPolicy(nameof(DeployedHistory.TenantKey));

        var plain = modelBuilder.Entity<DeployedPlainNote>();
        plain.ToTable("plain_notes");
        plain.Property(row => row.Id).HasColumnName("id").ValueGeneratedNever();
        plain.Property(row => row.TenantKey).HasColumnName("tenant_key");
        plain.WithRlsPolicy(nameof(DeployedPlainNote.TenantKey));

        var settings = modelBuilder.Entity<DeployedSetting>();
        settings.ToTable("settings", "workspace");
        settings.Property(row => row.Id).HasColumnName("id").ValueGeneratedNever();
        settings.Property(row => row.Name).HasColumnName("name");
    }

    // Provisioning lane: the admin creates the exempt roles and the schema, seeds one row per
    // tenant in each table plus an unowned history row, and gives the global settings table a
    // consumer policy of its own. No reserved policy exists yet.
    internal static Task<ProofDatabase> CreateProofAsync(
        PostgreSqlFixture postgres,
        CancellationToken token
    ) =>
        ProofDatabase.CreateAsync(
            postgres,
            async (proof, cancellation) =>
            {
                await CreateExemptRolesAsync(proof, cancellation);
                await using (var schema = First(proof.Admin))
                    await schema.Database.EnsureCreatedAsync(cancellation);

                await proof.AdminSqlAsync(
                    $"""
                    INSERT INTO {NotesTable} (id, "Tenant Key", owner_key, body)
                        VALUES ('{Guid.NewGuid()}', '{Alpha:D}', '{Alpha:D}', 'Alpha'),
                            ('{Guid.NewGuid()}', '{Beta:D}', '{Beta:D}', 'Beta');
                    INSERT INTO workspace.accounts (id, tenant_id)
                        VALUES ('{Guid.NewGuid()}', '{Alpha}'), ('{Guid.NewGuid()}', '{Beta}');
                    INSERT INTO workspace.history (id, tenant_key)
                        VALUES ('{Guid.NewGuid()}', '{Alpha:D}'), ('{Guid.NewGuid()}', '{Beta:D}'),
                            ('{Guid.NewGuid()}', NULL);
                    INSERT INTO plain_notes (id, tenant_key)
                        VALUES ('{Guid.NewGuid()}', '{Alpha:D}'), ('{Guid.NewGuid()}', '{Beta:D}');
                    INSERT INTO workspace.settings (id, name)
                        VALUES ('{Guid.NewGuid()}', 'Global'), ('{Guid.NewGuid()}', 'Shared');
                    ALTER TABLE workspace.settings ENABLE ROW LEVEL SECURITY;
                    CREATE POLICY consumer_settings ON workspace.settings FOR SELECT TO PUBLIC
                        USING (true);
                    """,
                    cancellation
                );
            },
            Tables,
            token
        );

    // Exempt roles must exist before a policy names them; MissingRole never does. The roles are
    // NOLOGIN, nobody is granted them, and they hold no privileges once each proof drops its
    // database, so they are created once and kept. Classes run in parallel: another session can
    // have created a role (duplicate_object) or be creating it right now (unique_violation).
    private static Task CreateExemptRolesAsync(ProofDatabase proof, CancellationToken token) =>
        proof.AdminSqlAsync(
            $"""
            DO $$ BEGIN
                CREATE ROLE {LaneRole} NOLOGIN;
            EXCEPTION WHEN duplicate_object OR unique_violation THEN NULL;
            END $$;
            DO $$ BEGIN
                CREATE ROLE {AuditorRole} NOLOGIN;
            EXCEPTION WHEN duplicate_object OR unique_violation THEN NULL;
            END $$;
            """,
            token
        );

    private sealed class FirstVersion(DbContextOptions<FirstVersion> options)
        : DeploymentDatabase(options)
    {
        private protected override int Version => 1;
    }

    private sealed class SecondVersion(DbContextOptions<SecondVersion> options)
        : DeploymentDatabase(options)
    {
        private protected override int Version => 2;
    }

    private sealed class MissingRoleVersion(DbContextOptions<MissingRoleVersion> options)
        : DeploymentDatabase(options)
    {
        private protected override int Version => 3;
    }
}

internal sealed class DeployedNote
{
    public Guid Id { get; set; }
    public string TenantKey { get; set; } = "";
    public string OwnerKey { get; set; } = "";
    public string Body { get; set; } = "";
}

internal sealed class DeployedAccount
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
}

internal sealed class DeployedHistory
{
    public Guid Id { get; set; }
    public string? TenantKey { get; set; }
}

internal sealed class DeployedPlainNote
{
    public Guid Id { get; set; }
    public string TenantKey { get; set; } = "";
}

internal sealed class DeployedSetting
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
}
