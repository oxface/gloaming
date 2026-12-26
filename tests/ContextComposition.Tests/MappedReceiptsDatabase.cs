using Gloaming.CommandReceipts.EntityFrameworkCore.Postgres;
using Gloaming.CommandReceipts.Postgres;
using Gloaming.Tenancy.EntityFrameworkCore.Postgres;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.ContextCompositionTests;

internal sealed class MappedReceiptsDatabase(DbContextOptions<MappedReceiptsDatabase> options)
    : DbContext(options)
{
    internal static PostgresCommandReceipts Receipts { get; } = new("orders");

    internal static MappedReceiptsDatabase Create(string connection) =>
        new(new DbContextOptionsBuilder<MappedReceiptsDatabase>().UseNpgsql(connection).Options);

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasRlsSetting("app.tenant_id");
        modelBuilder.ConfigurePostgresCommandReceiptTable("orders");
        modelBuilder
            .Entity("Gloaming.CommandReceipt:orders.command_receipts")
            .HasRlsPolicy("ScopeKey");
    }
}
