using System.Text.Json;
using Gloaming.ActorIdentity;
using Gloaming.Auditing;
using Gloaming.Auditing.EntityFrameworkCore;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.ContextCompositionTests;

// Registering a save capability is the whole installation, however EF's DI builds the context: no
// options here call ConfigureGloamingCapabilities.
public sealed class SaveCapabilityRegistrationTests(PostgreSqlFixture postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("AddDbContext")]
    [InlineData("AddDbContextPool")]
    [InlineData("AddDbContextFactory")]
    [InlineData("AddPooledDbContextFactory")]
    public async Task SaveCapability_RegisteredWithoutAnOptionsCall_RefusesAModifiedAudit(
        string host
    )
    {
        string connection = await postgres.CreateDatabaseAsync(Token);
        var services = new ServiceCollection();
        services.AddAuditValidation<AuditedDatabase>();
        void Configure(DbContextOptionsBuilder options) => options.UseNpgsql(connection);
        _ = host switch
        {
            "AddDbContext" => services.AddDbContext<AuditedDatabase>(Configure),
            "AddDbContextPool" => services.AddDbContextPool<AuditedDatabase>(Configure),
            "AddDbContextFactory" => services.AddDbContextFactory<AuditedDatabase>(Configure),
            _ => services.AddPooledDbContextFactory<AuditedDatabase>(Configure),
        };
        await using var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );
        await using var scope = provider.CreateAsyncScope();
        await using var database = scope.ServiceProvider.GetService<AuditedDatabase>()
            ?? provider.GetRequiredService<IDbContextFactory<AuditedDatabase>>().CreateDbContext();
        await database.Database.EnsureCreatedAsync(Token);
        await using (var transaction = await database.Database.BeginTransactionAsync(Token))
        {
            new EfAudit<AuditedDatabase>(database).Stage(Entry());
            await database.SaveChangesAsync(Token);
            await transaction.CommitAsync(Token);
        }

        var audits = database.Set<AuditRecord>();
        var audit = await audits.SingleAsync(Token);
        database.Entry(audit).Property(row => row.Outcome).CurrentValue = "edited";

        await Assert.ThrowsAsync<InvalidOperationException>(() => database.SaveChangesAsync(Token));
        Assert.Equal("accepted", await audits.Select(row => row.Outcome).SingleAsync(Token));
    }

    private static AuditEntry Entry() =>
        new(
            Guid.NewGuid(),
            DateTimeOffset.UnixEpoch,
            new ActorContext(Actor.System(new ActorId("importer"))),
            "documents",
            "document.changed",
            "document",
            "document:9",
            1,
            JsonSerializer.SerializeToElement(new { Version = 4 })
        );

    private sealed class AuditedDatabase(DbContextOptions<AuditedDatabase> options)
        : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder
                .ConfigureAudit("operations", "audit")
                .Property(row => row.Details)
                .HasColumnType("jsonb");
    }
}
