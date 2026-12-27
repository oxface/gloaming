using Gloaming.Tenancy.EntityFrameworkCore.Postgres;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.ContextCompositionTests;

// The deployment's model of the lane outbox: it selects the tenant policy and the one exempt role.
// The role differs per instance, so options must not share a cached model.
internal sealed class LaneOutboxDatabase(
    DbContextOptions<LaneOutboxDatabase> options,
    string exemptRole
) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasRlsSetting(LaneOutbox.Setting);
        TenantInboxDatabase.MapTenant(
            modelBuilder.Entity<OutboxTenant>(),
            LaneOutbox.Table,
            [exemptRole]
        );
    }
}
