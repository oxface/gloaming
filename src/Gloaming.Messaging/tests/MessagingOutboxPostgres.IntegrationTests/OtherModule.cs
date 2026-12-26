using Gloaming.Messaging.TestSupport;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Messaging.OutboxPostgres.IntegrationTests;

public sealed class OtherModule(DbContextOptions<OtherModule> options) : DbContext(options)
{
    internal static readonly StorageTable Table = new("Other Module", "Quoted Queue");

    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
        modelBuilder.MapOutboxRows(Table.Schema, Table.Name);
}
