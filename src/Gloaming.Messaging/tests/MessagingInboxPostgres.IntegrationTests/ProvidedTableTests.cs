using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Messaging.EntityFrameworkCore.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Messaging.InboxPostgres.IntegrationTests;

public sealed class ProvidedTableTests
{
    [Theory]
    [InlineData("converter")]
    [InlineData("shadow-property")]
    [InlineData("database-time-generation")]
    [InlineData("receipt-default")]
    [InlineData("code-length")]
    [InlineData("view")]
    [InlineData("dead-letter-index")]
    [InlineData("retention-index")]
    [InlineData("check-constraint")]
    [InlineData("nullable-name")]
    [InlineData("required-processed-at")]
    public void InboxMappingDriftFailsBeforeAnyConnection(string fault)
    {
        using var provider = Provider(fault);
        using var scope = provider.CreateScope();
        Assert.Equal(
            "Keep the InboxMessageRecord table, key, columns, foreign keys, indexes and check constraints that ConfigurePostgresInbox maps; a context may only add indexes, check constraints, annotations and tenant ownership of TenantKey.",
            Assert
                .Throws<InvalidOperationException>(() =>
                    scope.ServiceProvider.GetRequiredService<IInbox<FaultyInbox>>()
                )
                .Message
        );
    }

    [Theory]
    [InlineData("none")]
    [InlineData("added-index")]
    [InlineData("renamed-retention-index")]
    [InlineData("required-concurrent-tenant")]
    [InlineData("query-filter")]
    public void ContextAdditionsKeepTheProvidedInbox(string addition)
    {
        using var provider = Provider(addition);
        using var scope = provider.CreateScope();
        _ = scope.ServiceProvider.GetRequiredService<IInbox<FaultyInbox>>();
    }

    private static ServiceProvider Provider(string fault)
    {
        var services = new ServiceCollection();
        services.AddDbContext<FaultyInbox>(options =>
            options
                .UseNpgsql("Host=not-opened;Database=not-used;Username=not-used")
                .ReplaceService<IModelCacheKeyFactory, FaultyModelKey>()
        );
        services.AddSingleton(new Fault(fault));
        services.AddPostgresInbox<FaultyInbox>();
        return services.BuildServiceProvider();
    }

    public sealed record Fault(string Name);

    public sealed class FaultyInbox(DbContextOptions<FaultyInbox> options, Fault fault)
        : DbContext(options)
    {
        internal string Fault => fault.Name;

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            var inbox = modelBuilder.ConfigurePostgresInbox("fixed", "inbox");
            switch (fault.Name)
            {
                case "converter":
                    inbox.Property(row => row.MessageName).HasConversion(v => v, v => v);
                    break;
                case "shadow-property":
                    inbox.Property<string>("Extra");
                    break;
                case "database-time-generation":
                    inbox.Property(row => row.ReceivedAt).ValueGeneratedNever();
                    break;
                case "receipt-default":
                    inbox.Property(row => row.ReceiptId).HasDefaultValueSql("uuidv7()");
                    break;
                case "code-length":
                    inbox.Property(row => row.LastFailureCode).HasMaxLength(64);
                    break;
                case "view":
                    inbox.ToView("inbox_view", "fixed");
                    break;
                case "dead-letter-index":
                    inbox
                        .HasIndex(row => new
                        {
                            row.SubscriptionKey,
                            row.ProducerKey,
                            row.DeadLetteredAt,
                            row.MessageId,
                        })
                        .HasFilter(null);
                    break;
                case "retention-index":
                    inbox
                        .HasIndex(row => new
                        {
                            row.SubscriptionKey,
                            row.ProducerKey,
                            row.ProcessedAt,
                            row.MessageId,
                        })
                        .HasFilter(null);
                    break;
                case "check-constraint":
                    inbox.Metadata.RemoveCheckConstraint("ck_inbox_recovery_state");
                    break;
                case "nullable-name":
                    inbox.Property(row => row.MessageName).IsRequired(false);
                    break;
                case "required-processed-at":
                    inbox.Property(row => row.ProcessedAt).IsRequired();
                    break;
                case "added-index":
                    inbox.HasIndex(row => new { row.SubscriptionKey, row.ProcessedAt });
                    break;
                case "renamed-retention-index":
                    inbox
                        .HasIndex(row => new
                        {
                            row.SubscriptionKey,
                            row.ProducerKey,
                            row.ProcessedAt,
                            row.MessageId,
                        })
                        .HasDatabaseName("ix_inbox_processed_retention");
                    break;
                case "required-concurrent-tenant":
                    inbox.Property(row => row.TenantKey).IsRequired().IsConcurrencyToken();
                    break;
                case "query-filter":
                    inbox.HasQueryFilter(row => row.SubscriptionKey == "hidden");
                    break;
            }
        }
    }

    private sealed class FaultyModelKey : IModelCacheKeyFactory
    {
        public object Create(DbContext context, bool designTime) =>
            (context.GetType(), ((FaultyInbox)context).Fault, designTime);
    }
}
