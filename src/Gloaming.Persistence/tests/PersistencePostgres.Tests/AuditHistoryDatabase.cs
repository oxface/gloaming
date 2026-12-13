using Gloaming.Auditing.EntityFrameworkCore;
using Gloaming.Persistence.EntityFrameworkCore.Postgres;
using Gloaming.Tenancy;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Persistence.Postgres.Tests;

// Executable consumer of a table another Gloaming package configures: Auditing maps the history
// and has no dependency on the RLS package; the consumer selects its policy column. The context
// has no tenant-owned table, so the policy-only selection alone turns on runtime setup.
internal sealed class AuditHistoryDatabase(DbContextOptions<AuditHistoryDatabase> options)
    : DbContext(options)
{
    internal const string Setting = "consumer.tenant_key";
    internal const string Alpha = "tenant:alpha";
    internal DbSet<AuditRecord> History => Set<AuditRecord>();

    // The consumer may tune the mapping Auditing supplies: a bounded tenant_key is varchar, like
    // agent and conversation PartitionKey columns, whose policy PostgreSQL deparses with ::text.
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        var history = modelBuilder.ConfigureAudit("workspace", "history");
        history.Property(row => row.TenantKey).HasMaxLength(200);
        history.WithRlsPolicy(nameof(AuditRecord.TenantKey), Setting);
    }

    internal static AuditHistoryDatabase ForAdmin(string connection) =>
        new(new DbContextOptionsBuilder<AuditHistoryDatabase>().UseNpgsql(connection).Options);

    internal static Task<ProofDatabase> CreateProofAsync(
        PostgreSqlFixture postgres,
        CancellationToken token
    ) => ProofDatabase.CreateAsync(postgres, ProvisionAsync, "workspace.history", token);

    private static async Task ProvisionAsync(ProofDatabase proof, CancellationToken token)
    {
        await using (var database = ForAdmin(proof.Admin))
            await database.Database.EnsureCreatedAsync(token);

        // Provisioning lane. The NULL tenant_key row becomes invisible under the policy.
        await proof.AdminSqlAsync(
            $"""
            INSERT INTO workspace.history (id, occurred_at, actor_kind, source, action,
                subject_type, outcome, schema_version, details, tenant_key)
            SELECT gen_random_uuid(), now(), 1, 'proof', action, 'note', 'ok', 1, '{"{}"}', tenant
            FROM (VALUES ('Alpha', '{Alpha}'), ('Beta', 'tenant:beta'), ('Unowned', NULL))
                AS rows (action, tenant);
            """,
            token
        );
        var migration = new MigrationBuilder("Npgsql.EntityFrameworkCore.PostgreSQL");
        migration.EnableTenantRowSecurity("history", "tenant_key", Setting, "workspace");
        await proof.ApplyAsync(migration, token);
    }
}

internal sealed class AuditHistoryOperation : IAsyncDisposable
{
    private readonly ServiceProvider _provider;
    private readonly AsyncServiceScope _scope;
    internal AuditHistoryDatabase Database { get; }

    internal AuditHistoryOperation(string connection, string tenant)
    {
        var services = new ServiceCollection();
        services.AddScoped<TenantContextAccessor>();
        services.AddScoped<ITenantContextAccessor>(provider =>
            provider.GetRequiredService<TenantContextAccessor>()
        );
        services.AddAuditValidation<AuditHistoryDatabase>();
        services.AddPostgresTenantRowSecurity<AuditHistoryDatabase>();
        services.AddDbContext<AuditHistoryDatabase>(
            (provider, options) =>
                options.UseNpgsql(connection).UseRls<AuditHistoryDatabase>(provider)
        );
        _provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true }
        );
        _scope = _provider.CreateAsyncScope();
        _scope
            .ServiceProvider.GetRequiredService<TenantContextAccessor>()
            .Initialize(TenantContext.ForTenant(new(tenant)));
        Database = _scope.ServiceProvider.GetRequiredService<AuditHistoryDatabase>();
    }

    public async ValueTask DisposeAsync()
    {
        await _scope.DisposeAsync();
        await _provider.DisposeAsync();
    }
}
