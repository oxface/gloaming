using Gloaming.Tenancy.EntityFrameworkCore.Postgres;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.ContextCompositionTests;

internal sealed class TenantOutboxDatabase(DbContextOptions<TenantOutboxDatabase> options)
    : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        var outbox = modelBuilder.Entity<OutboxView>();
        outbox.ToTable(LaneOutbox.Table.Name, LaneOutbox.Table.Schema);
        outbox.HasKey(row => row.MessageId);
        outbox.Property(row => row.MessageId).HasColumnName("message_id");
        outbox.Property(row => row.TenantKey).HasColumnName("tenant_key");
        outbox.HasRlsPolicy(nameof(OutboxView.TenantKey));
        modelBuilder.HasRlsSetting(LaneOutbox.Setting);
    }
}
