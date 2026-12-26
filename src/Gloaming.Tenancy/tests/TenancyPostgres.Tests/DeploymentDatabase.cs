using Gloaming.Tenancy.EntityFrameworkCore;
using Gloaming.Tenancy.EntityFrameworkCore.Postgres;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Gloaming.Tenancy.Postgres.Tests;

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
                .HasRls();
        else
            notes
                .HasTenantOwnership(row => row.TenantKey, () => RequiredTenant, "TenantScope")
                .HasRls();

        modelBuilder.HasRlsSetting(Setting);
        var accounts = modelBuilder.Entity<DeployedAccount>();
        accounts.ToTable("accounts", "workspace");
        accounts.Property(row => row.Id).HasColumnName("id").ValueGeneratedNever();
        accounts.Property(row => row.TenantId).HasColumnName("tenant_id");
        accounts.HasRlsPolicy(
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
            history.HasRlsPolicy(nameof(DeployedHistory.TenantKey));

        var plain = modelBuilder.Entity<DeployedPlainNote>();
        plain.ToTable("plain_notes");
        plain.Property(row => row.Id).HasColumnName("id").ValueGeneratedNever();
        plain.Property(row => row.TenantKey).HasColumnName("tenant_key");
        plain.HasRlsPolicy(nameof(DeployedPlainNote.TenantKey));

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
