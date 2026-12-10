using Gloaming.EntityFrameworkCore;
using Gloaming.Persistence.EntityFrameworkCore;
using Gloaming.Persistence.EntityFrameworkCore.Postgres;
using Gloaming.Tenancy;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Persistence.Postgres.Tests;

// Executable mixed consumer: EF-default Guid -> uuid ownership plus a text-policy table, such as
// an audit tenant key, under one setting. The consumer admits one tenant spelling, Guid "D", and
// writes exactly that value to the text column.
internal sealed class LedgerDatabase(
    DbContextOptions<LedgerDatabase> options,
    ITenantContextAccessor tenancy
) : DbContext(options)
{
    internal const string Setting = "consumer.tenant_id";
    internal const string Tables = "workspace.\"Ledger Entries\", workspace.ledger_audit";
    internal static readonly Guid Alpha = Guid.Parse("6f9619ff-8b86-d011-b42d-00c04fc964ff");
    internal static readonly Guid Beta = Guid.Parse("0b1d6c1e-5c49-4f43-9b47-2a8f1f7e2c10");
    internal static readonly Guid AlphaEntryId = Guid.Parse("a0000000-0000-0000-0000-000000000001");
    internal static readonly Guid BetaEntryId = Guid.Parse("b0000000-0000-0000-0000-000000000001");

    internal Guid RequiredTenant => Guid.Parse(tenancy.Current.RequireTenant().Value);
    internal DbSet<LedgerEntry> Entries => Set<LedgerEntry>();
    internal DbSet<LedgerAudit> Audits => Set<LedgerAudit>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        var entries = modelBuilder.Entity<LedgerEntry>();
        entries.ToTable("Ledger Entries", "workspace");
        entries.HasKey(row => row.Id);
        entries.Property(row => row.Id).HasColumnName("id").ValueGeneratedNever();
        entries.Property(row => row.Owner).HasColumnName("Owner\"Id");
        entries.Property(row => row.Body).HasColumnName("body");
        entries
            .HasTenantOwnership(row => row.Owner, () => RequiredTenant, "OwnerScope")
            .WithRls(Setting);

        // Not tenant-owned in EF: like Gloaming audit history, only its deployed text policy
        // scopes it, which WithRlsPolicy declares for the verifier. It matches only the exact
        // tenant spelling; NULL rows are invisible.
        var audits = modelBuilder.Entity<LedgerAudit>();
        audits.ToTable("ledger_audit", "workspace");
        audits.HasKey(row => row.Id);
        audits.Property(row => row.Id).HasColumnName("id").ValueGeneratedNever();
        audits.Property(row => row.TenantKey).HasColumnName("tenant_key");
        audits.Property(row => row.Action).HasColumnName("action");
        audits.WithRlsPolicy(nameof(LedgerAudit.TenantKey), Setting);
    }

    internal static Task<ProofDatabase> CreateProofAsync(
        PostgreSqlFixture postgres,
        CancellationToken token
    ) => ProofDatabase.CreateAsync(postgres, ProvisionAsync, Tables, token);

    internal static MigrationBuilder Policies(bool enable)
    {
        var migration = new MigrationBuilder("Npgsql.EntityFrameworkCore.PostgreSQL");
        if (enable)
        {
            migration.EnableTenantRowSecurity(
                "Ledger Entries",
                "Owner\"Id",
                Setting,
                "workspace",
                TenantColumnType.Uuid
            );
            migration.EnableTenantRowSecurity("ledger_audit", "tenant_key", Setting, "workspace");
        }
        else
        {
            migration.DisableTenantRowSecurity("Ledger Entries", "workspace");
            migration.DisableTenantRowSecurity("ledger_audit", "workspace");
        }

        return migration;
    }

    private static async Task ProvisionAsync(ProofDatabase proof, CancellationToken token)
    {
        using var tenancy = new TenantContextAccessor();
        tenancy.Initialize(TenantContext.ForTenant(new(Alpha.ToString("D"))));
        await using (
            var database = new LedgerDatabase(
                new DbContextOptionsBuilder<LedgerDatabase>().UseNpgsql(proof.Admin).Options,
                tenancy
            )
        )
            await database.Database.EnsureCreatedAsync(token);

        // Provisioning lane, no runtime interceptors. The uppercase and NULL audit keys are text
        // rows hidden from Alpha: another spelling is a different text key, not a leak.
        await proof.AdminSqlAsync(
            $"""
            INSERT INTO workspace."Ledger Entries" (id, "Owner""Id", body) VALUES
                ('{AlphaEntryId}', '{Alpha}', 'Alpha'),
                ('{BetaEntryId}', '{Beta}', 'Beta');
            INSERT INTO workspace.ledger_audit (id, tenant_key, action) VALUES
                ('{Guid.NewGuid()}', '{Alpha:D}', 'Alpha'),
                ('{Guid.NewGuid()}', '{Beta:D}', 'Beta'),
                ('{Guid.NewGuid()}', '{Alpha.ToString("D").ToUpperInvariant()}', 'Uppercase'),
                ('{Guid.NewGuid()}', NULL, 'Unowned');
            """,
            token
        );
        await proof.ApplyAsync(Policies(true), token);
    }
}

internal sealed class LedgerEntry
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid Owner { get; set; }
    public string Body { get; set; } = "";
}

internal sealed class LedgerAudit
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string? TenantKey { get; set; }
    public string Action { get; set; } = "";
}

internal sealed class LedgerOperation : IAsyncDisposable
{
    private readonly ServiceProvider _provider;
    private readonly AsyncServiceScope _scope;
    internal LedgerDatabase Database { get; }

    internal LedgerOperation(
        string connection,
        string? tenant,
        bool validateWrites = true,
        Action<DbContextOptionsBuilder>? configure = null
    )
    {
        var services = new ServiceCollection();
        services.AddScoped<TenantContextAccessor>();
        services.AddScoped<ITenantContextAccessor>(provider =>
            provider.GetRequiredService<TenantContextAccessor>()
        );
        services.AddPostgresTenantRowSecurity<LedgerDatabase>();
        if (validateWrites)
            services.AddTenantOwnershipValidation<LedgerDatabase, Guid>(context =>
                context.RequiredTenant
            );
        else
            // Deliberate faulty consumer, to prove PostgreSQL rejects writes without the EF guard.
            services.TryAddGloamingCapability<LedgerDatabase>(
                "tenant-ownership",
                CapabilityPhase.Validate,
                (_, _) => { }
            );

        services.AddDbContext<LedgerDatabase>(
            (provider, options) =>
            {
                options.UseNpgsql(connection);
                configure?.Invoke(options);
                options.UseRls<LedgerDatabase>(provider);
            }
        );
        _provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true }
        );
        _scope = _provider.CreateAsyncScope();
        var accessor = _scope.ServiceProvider.GetRequiredService<TenantContextAccessor>();
        if (tenant is not null)
            accessor.Initialize(TenantContext.ForTenant(new(tenant)));

        Database = _scope.ServiceProvider.GetRequiredService<LedgerDatabase>();
    }

    public async ValueTask DisposeAsync()
    {
        await _scope.DisposeAsync();
        await _provider.DisposeAsync();
    }
}
