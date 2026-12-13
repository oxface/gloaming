using Gloaming.Persistence.EntityFrameworkCore;
using Gloaming.Persistence.EntityFrameworkCore.Postgres;
using Gloaming.Tenancy;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Gloaming.Persistence.Postgres.Tests;

// Executable consumer of policy scaffolding. Its migrations in ScaffoldedMigrations/ were generated
// with `dotnet ef migrations add` from successive versions of this model: a squashed initial
// schema, a wider ownership column, the adoption of a table whose policy an explicit helper
// deployed, an exempt role on the ledger and a second exempt role. Categories is a deliberately
// global table and gets no policy.
internal sealed class ScaffoldedDatabase(
    DbContextOptions<ScaffoldedDatabase> options,
    ITenantContextAccessor tenancy
) : DbContext(options)
{
    internal const string Setting = "consumer.tenant_id";

    // Exempt roles of the ledger's lane policy. Roles are cluster-wide; see CreateProofAsync.
    internal const string LaneRole = "scaffolded_lane";
    internal const string AuditorRole = "scaffolded_auditor";
    internal const string Tables =
        "workspace.\"Scaffolded Notes\", workspace.ledger, workspace.audit, workspace.archive, workspace.categories";
    internal static readonly Guid Alpha = Guid.Parse("8a4f6e1c-36d2-4b8e-9f5a-1c2d3e4f5a6b");
    internal static readonly Guid Beta = Guid.Parse("1b2c3d4e-5f60-4718-8293-a4b5c6d7e8f9");

    internal string RequiredTenant => tenancy.Current.RequireTenant().Value;

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema("workspace");

        var notes = modelBuilder.Entity<ScaffoldedNote>();
        notes.ToTable("Scaffolded Notes");
        notes.Property(row => row.Id).ValueGeneratedNever();
        notes.Property(row => row.Tenant).HasColumnName("Tenant Key").HasMaxLength(200);
        notes
            .HasTenantOwnership(row => row.Tenant, () => RequiredTenant, "TenantScope")
            .WithRls(Setting);

        var ledger = modelBuilder.Entity<ScaffoldedLedgerEntry>();
        ledger.ToTable("ledger");
        ledger.Property(row => row.Id).ValueGeneratedNever();
        ledger.Property(row => row.OwnerId).HasColumnName("owner_id");
        ledger.WithRlsPolicy(
            nameof(ScaffoldedLedgerEntry.OwnerId),
            Setting,
            exemptRoles: [LaneRole, AuditorRole]
        );

        var audit = modelBuilder.Entity<ScaffoldedAudit>();
        audit.ToTable("audit");
        audit.Property(row => row.Id).ValueGeneratedNever();
        audit.Property(row => row.TenantKey).HasColumnName("tenant_key");
        audit.WithRlsPolicy(nameof(ScaffoldedAudit.TenantKey), Setting);

        var archive = modelBuilder.Entity<ScaffoldedArchive>();
        archive.ToTable("archive");
        archive.Property(row => row.Id).ValueGeneratedNever();
        archive.Property(row => row.TenantKey).HasColumnName("tenant_key");
        archive.WithRlsPolicy(nameof(ScaffoldedArchive.TenantKey), Setting);

        var categories = modelBuilder.Entity<ScaffoldedCategory>();
        categories.ToTable("categories");
        categories.Property(row => row.Id).ValueGeneratedNever();
    }

    // Migration authority's context. Tenancy is never established: applying migrations reads no
    // tenant-owned rows through EF.
    internal static ScaffoldedDatabase Migrating(
        string connection,
        bool scaffolding = true,
        Action<DbContextOptionsBuilder>? configure = null
    )
    {
        var options = new DbContextOptionsBuilder<ScaffoldedDatabase>().UseNpgsql(connection);
        if (scaffolding)
            options.UseTenantRowSecurityMigrations();

        configure?.Invoke(options);
        return new(options.Options, new TenantContextAccessor());
    }

    // Provisioning lane: the admin creates the ledger's exempt roles, applies migrations up to
    // `target` and seeds one row per tenant in each table, plus an unowned audit row and two global
    // categories.
    internal static Task<ProofDatabase> CreateProofAsync(
        PostgreSqlFixture postgres,
        CancellationToken token,
        string? target = null,
        bool scaffolding = true
    ) =>
        ProofDatabase.CreateAsync(
            postgres,
            async (proof, cancellation) =>
            {
                await CreateExemptRolesAsync(proof, cancellation);
                await using (var database = Migrating(proof.Admin, scaffolding))
                    await database.Database.MigrateAsync(target, cancellation);

                await proof.AdminSqlAsync(
                    $"""
                    INSERT INTO workspace."Scaffolded Notes" ("Id", "Tenant Key", "Body")
                        VALUES ('{Guid.NewGuid()}', '{Alpha:D}', 'Alpha'),
                            ('{Guid.NewGuid()}', '{Beta:D}', 'Beta');
                    INSERT INTO workspace.ledger ("Id", owner_id, "Amount")
                        VALUES ('{Guid.NewGuid()}', '{Alpha}', 1), ('{Guid.NewGuid()}', '{Beta}', 2);
                    INSERT INTO workspace.audit ("Id", tenant_key, "Action")
                        VALUES ('{Guid.NewGuid()}', '{Alpha:D}', 'Alpha'),
                            ('{Guid.NewGuid()}', '{Beta:D}', 'Beta'),
                            ('{Guid.NewGuid()}', NULL, 'Unowned');
                    INSERT INTO workspace.archive ("Id", tenant_key, "Body")
                        VALUES ('{Guid.NewGuid()}', '{Alpha:D}', 'Alpha'),
                            ('{Guid.NewGuid()}', '{Beta:D}', 'Beta');
                    INSERT INTO workspace.categories ("Id", "Name")
                        VALUES ('{Guid.NewGuid()}', 'Global'), ('{Guid.NewGuid()}', 'Shared');
                    """,
                    cancellation
                );
            },
            Tables,
            token
        );

    // Exempt roles must exist before a policy names them. Roles are cluster-wide, and only
    // ScaffoldingTests, whose tests run one at a time, uses these. They are NOLOGIN, nobody is
    // granted them, and they hold no privileges once each proof drops its database, so they are
    // created once and kept.
    internal static Task CreateExemptRolesAsync(ProofDatabase proof, CancellationToken token) =>
        proof.AdminSqlAsync(
            $"""
            DO $$ BEGIN
                IF NOT EXISTS (SELECT FROM pg_roles WHERE rolname = '{LaneRole}') THEN
                    CREATE ROLE {LaneRole} NOLOGIN;
                END IF;
                IF NOT EXISTS (SELECT FROM pg_roles WHERE rolname = '{AuditorRole}') THEN
                    CREATE ROLE {AuditorRole} NOLOGIN;
                END IF;
            END $$;
            """,
            token
        );
}

// Design-time options install the scaffolding; the connection is never opened.
internal sealed class ScaffoldedDatabaseFactory : IDesignTimeDbContextFactory<ScaffoldedDatabase>
{
    public ScaffoldedDatabase CreateDbContext(string[] args) =>
        ScaffoldedDatabase.Migrating("Host=design-time-only");
}

internal sealed class ScaffoldedNote
{
    public Guid Id { get; set; }
    public string Tenant { get; set; } = "";
    public string Body { get; set; } = "";
}

internal sealed class ScaffoldedLedgerEntry
{
    public Guid Id { get; set; }
    public Guid OwnerId { get; set; }
    public decimal Amount { get; set; }
}

internal sealed class ScaffoldedAudit
{
    public Guid Id { get; set; }
    public string? TenantKey { get; set; }
    public string Action { get; set; } = "";
}

internal sealed class ScaffoldedArchive
{
    public Guid Id { get; set; }
    public string TenantKey { get; set; } = "";
    public string Body { get; set; } = "";
}

internal sealed class ScaffoldedCategory
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
}
