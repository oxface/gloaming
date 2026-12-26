using Gloaming.Messaging;
using Gloaming.Messaging.EntityFrameworkCore.Postgres;
using Gloaming.Tenancy.EntityFrameworkCore.Postgres;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.ContextCompositionTests;

internal sealed class MappedOutboxDatabase(DbContextOptions<MappedOutboxDatabase> options)
    : DbContext(options)
{
    internal const string CountAsAlpha =
        "SET app.tenant_id = 'alpha'; SELECT count(*) FROM messaging.outbox";

    internal static StorageTable Outbox { get; } = new("messaging", "outbox");

    internal static MappedOutboxDatabase Create(string connection) =>
        new(new DbContextOptionsBuilder<MappedOutboxDatabase>().UseNpgsql(connection).Options);

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasRlsSetting("app.tenant_id");
        modelBuilder.ConfigurePostgresOutboxTable(Outbox);
        modelBuilder.Entity("Gloaming.Outbox:messaging.outbox").HasRlsPolicy("TenantKey");
    }
}
