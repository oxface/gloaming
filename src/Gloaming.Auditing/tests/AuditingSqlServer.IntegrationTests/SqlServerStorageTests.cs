using Gloaming.Auditing.EntityFrameworkCore;
using Gloaming.Auditing.TestSupport;
using Gloaming.EntityFrameworkCore;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Auditing.SqlServer.IntegrationTests;

// What the shared behaviour can't state for every database: SQL Server column types that round
// what a consumer assigns. The guard compares no stored value, and this case fails if it starts to.
public sealed class SqlServerStorageTests(SqlServerFixture sqlServer)
{
    private readonly SqlServerDatabase _provider = new(sqlServer);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task SavedAudit_StoredInRoundingColumns_IsAcceptedOnTheNextSave()
    {
        await using var services = new ServiceCollection()
            .AddAuditValidation<RoundingAuditDatabase>()
            .BuildServiceProvider();
        var options = _provider
            .Use(
                new DbContextOptionsBuilder<RoundingAuditDatabase>(),
                await _provider.CreateDatabaseAsync(Token)
            )
            .ConfigureGloamingCapabilities<RoundingAuditDatabase>(services)
            .Options;
        await using var database = new RoundingAuditDatabase(options, _provider);
        await database.Database.EnsureCreatedAsync(Token);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        var occurredAt = new DateTimeOffset(2026, 12, 22, 0, 0, 0, TimeSpan.Zero).AddTicks(12_345);
        new EfAudit<RoundingAuditDatabase>(database).Stage(
            AuditConsumer.Entry(occurredAt: occurredAt)
        );
        var staged = database.ChangeTracker.Entries<AuditRecord>().Single();
        staged.Property(RoundingAuditDatabase.Cost).CurrentValue = 1.239m;
        await database.SaveChangesAsync(Token);

        database.Add(new BusinessRow { Id = Guid.NewGuid(), Name = "Second save" });
        Assert.Equal(1, await database.SaveChangesAsync(Token));

        var stored = await database
            .Set<AuditRecord>()
            .Select(row => new
            {
                row.OccurredAt,
                Cost = EF.Property<decimal>(row, RoundingAuditDatabase.Cost),
            })
            .SingleAsync(Token);
        Assert.Equal(occurredAt.AddTicks(-2_345), stored.OccurredAt);
        Assert.Equal(1.24m, stored.Cost);
    }
}

// A consumer whose audit table keeps milliseconds and two decimals.
internal sealed class RoundingAuditDatabase(
    DbContextOptions<RoundingAuditDatabase> options,
    TestDatabase provider
) : DbContext(options)
{
    internal const string Cost = "Cost";

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        var audit = modelBuilder.ConfigureAudit("operations", "rounded_log");
        provider.MapJson(audit.Property(row => row.Details));
        audit.Property(row => row.OccurredAt).HasColumnType("datetimeoffset(3)");
        audit.Property<decimal>(Cost).HasColumnName("cost").HasColumnType("numeric(9,2)");
        modelBuilder.Entity<BusinessRow>().ToTable("documents", "operations");
    }
}
