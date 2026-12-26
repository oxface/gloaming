using Gloaming.Auditing.EntityFrameworkCore;
using Gloaming.Tenancy;
using Gloaming.Tenancy.EntityFrameworkCore.Postgres;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Tenancy.Postgres.Tests;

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
        history.HasRlsPolicy(nameof(AuditRecord.TenantKey));
        modelBuilder.HasRlsSetting(Setting);
    }

    internal static AuditHistoryDatabase ForAdmin(string connection) =>
        new(new DbContextOptionsBuilder<AuditHistoryDatabase>().UseNpgsql(connection).Options);

    internal static Task<ProofDatabase> CreateProofAsync(
        PostgreSqlFixture postgres,
        CancellationToken token
    ) => ProofDatabase.CreateAsync(postgres, ProvisionAsync, "workspace.history", token);

    private static async Task ProvisionAsync(ProofDatabase proof, CancellationToken token)
    {
        await using var database = ForAdmin(proof.Admin);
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
        await TenantRls.ApplyAsync(database, token);
    }
}
