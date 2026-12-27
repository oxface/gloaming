using Gloaming.Messaging;
using Gloaming.Tenancy.EntityFrameworkCore.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Gloaming.ContextCompositionTests;

internal sealed class TenantInboxDatabase(DbContextOptions<TenantInboxDatabase> options)
    : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasRlsSetting(TenantInbox.Setting);
        var note = modelBuilder.Entity<Note>();
        note.ToTable("note", "receiver");
        note.Property(row => row.Id).HasColumnName("id");
        note.Property(row => row.TenantKey).HasColumnName("tenant_key");
        note.HasRlsPolicy(nameof(Note.TenantKey));
        MapTenant(modelBuilder.Entity<InboxTenant>(), TenantInbox.Inbox);
        MapTenant(modelBuilder.Entity<OutboxTenant>(), TenantInbox.Outbox);
    }

    internal static void MapTenant<TRow>(
        EntityTypeBuilder<TRow> row,
        StorageTable table,
        IReadOnlyCollection<string>? exemptRoles = null
    )
        where TRow : MessageTenant
    {
        row.ToTable(table.Name, table.Schema, mapped => mapped.ExcludeFromMigrations());
        row.HasKey(message => message.MessageId);
        row.Property(message => message.MessageId).HasColumnName("message_id");
        row.Property(message => message.TenantKey).HasColumnName("tenant_key");
        row.HasRlsPolicy(nameof(MessageTenant.TenantKey), exemptRoles);
    }
}
