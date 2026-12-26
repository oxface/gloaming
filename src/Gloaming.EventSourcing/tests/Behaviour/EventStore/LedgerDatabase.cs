using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.EventSourcing.EventStoreBehaviour;

// The options carry the database (UseLedger), so pooled and container-built contexts keep EF's
// single-options constructor. The JSON columns are the consumer's mapping for that database.
public sealed class LedgerDatabase(DbContextOptions<LedgerDatabase> options) : DbContext(options)
{
    private readonly TestDatabase _provider = LedgerOptions.Provider(options);

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        var model = modelBuilder;
        model.ConfigureEventSourcingStorage<LedgerStream, StoredEventRecord>(
            new() { Schema = "ledger" }
        );
        _provider.MapJson(model.Entity<StoredEventRecord>().Property(row => row.Payload));
        var balance = model.Entity<BalanceRow>();
        balance.ToTable("balances", "ledger");
        balance.HasKey(row => row.LedgerId);
        balance
            .HasOne<LedgerStream>()
            .WithMany()
            .HasForeignKey(row => row.LedgerId)
            .OnDelete(DeleteBehavior.Restrict);
        balance.Property(row => row.Version).IsConcurrencyToken().ValueGeneratedNever();
        _provider.MapJson(balance.Property(row => row.State));
        model.Entity<LedgerLabel>().ToTable("labels", "ledger").HasKey(row => row.Name);
    }
}
