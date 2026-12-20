using System.Transactions;
using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Messaging.Hosting;
using Gloaming.Messaging.Postgres;
using Gloaming.Messaging.TestSupport;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using static Gloaming.Messaging.InboxPostgres.IntegrationTests.InboxProof;

namespace Gloaming.Messaging.InboxPostgres.IntegrationTests;

public sealed class RegistrationTests(PostgreSqlFixture fixture)
{
    [Fact]
    public async Task SameSubscriptionAndIdentityStayIndependentAcrossTypedContextsAndInboxOnlyNeedsNoPublisher()
    {
        string connection = await DatabaseAsync(fixture);
        var services = Services(connection);
        services.AddDbContext<InboxOnlyConsumer>(options => options.UseNpgsql(connection));
        services.AddPostgresInbox<InboxOnlyConsumer>(InboxOnlyConsumer.Inbox);
        services.AddPostgresInboxProcessor<InboxOnlyConsumer>(
            InboxOnlyConsumer.Inbox,
            new(TimeSpan.FromSeconds(1))
        );
        services.AddInboxHandler<InboxOnlyConsumer, OtherHandler>("render");
        await using var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );
        await using (var setup = provider.CreateAsyncScope())
        {
            var other = setup.ServiceProvider.GetRequiredService<InboxOnlyConsumer>();
            await other.GetService<IRelationalDatabaseCreator>().CreateTablesAsync(Token);
            await other.CreateInboxAsync(InboxOnlyConsumer.Inbox, Token);
            Assert.Null(other.Model.FindEntityType(typeof(OutboxRow)));
            Assert.Null(setup.ServiceProvider.GetService<IOutbox<InboxOnlyConsumer>>());
            Assert.Null(setup.ServiceProvider.GetService<IOutboxDispatcher<InboxOnlyConsumer>>());
            Assert.Null(setup.ServiceProvider.GetService<IMessagePublisher>());
            Assert.Null(setup.ServiceProvider.GetService<DbContext>());
        }
        var message = Message();
        await ReceiveAsync(provider, message);
        await using (var intake = provider.CreateAsyncScope())
        {
            var other = intake.ServiceProvider.GetRequiredService<InboxOnlyConsumer>();
            await using var transaction = await other.Database.BeginTransactionAsync(Token);
            Assert.Equal(
                InboxReceiveResult.Queued,
                await intake
                    .ServiceProvider.GetRequiredService<IInbox<InboxOnlyConsumer>>()
                    .ReceiveAsync(transaction.GetDbTransaction(), "render", message, Token)
            );
            await transaction.CommitAsync(Token);
        }
        Assert.Equal(InboxProcessingResult.Processed, await ProcessAsync(provider));
        await using (var processing = provider.CreateAsyncScope())
            Assert.Equal(
                InboxProcessingResult.Processed,
                await processing.ServiceProvider.ProcessNextAsync<InboxOnlyConsumer>(
                    "render",
                    Token
                )
            );
        await using var read = provider.CreateAsyncScope();
        var first = read.ServiceProvider.GetRequiredService<InboxConsumer>();
        var second = read.ServiceProvider.GetRequiredService<InboxOnlyConsumer>();
        Assert.Equal(7, (await first.Set<HandledItem>().SingleAsync(Token)).Value);
        Assert.Equal(42, (await second.Set<HandledItem>().SingleAsync(Token)).Value);
        Assert.NotNull((await first.Set<InboxRow>().SingleAsync(Token)).ProcessedAt);
        Assert.NotNull((await second.Set<InboxRow>().SingleAsync(Token)).ProcessedAt);
    }

    [Fact]
    public async Task RegistrationPassesItsPayloadBudgetToIntake()
    {
        var services = new ServiceCollection();
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            services.AddPostgresInbox<InboxConsumer>(Inbox, 0)
        );
        services.AddPostgresInbox<InboxConsumer>(Inbox, 8);
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        using var payload = System.Text.Json.JsonDocument.Parse("[\"12345\"]");

        // The budget is checked before the transaction is used.
        var refused = await Assert.ThrowsAsync<System.Text.Json.JsonException>(() =>
            scope
                .ServiceProvider.GetRequiredService<IInbox<InboxConsumer>>()
                .ReceiveAsync(
                    new UnusedTransaction(),
                    "subscription",
                    new(Guid.NewGuid(), "producer", "name", 1, payload.RootElement),
                    TestContext.Current.CancellationToken
                )
        );
        Assert.Equal("The message payload exceeds 8 bytes of JSON text.", refused.Message);
    }

    [Fact]
    public void IntakeAndDeadLettersStayScopedWithoutResolvingAContext()
    {
        var services = new ServiceCollection();
        services.AddPostgresInbox<InboxConsumer>(Inbox);
        services.AddPostgresInboxDeadLetters<InboxConsumer>(Inbox);
        using var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );
        using var first = provider.CreateScope();
        using var second = provider.CreateScope();

        var inbox = first.ServiceProvider.GetRequiredService<IInbox<InboxConsumer>>();
        Assert.Same(inbox, first.ServiceProvider.GetRequiredService<IInbox<InboxConsumer>>());
        Assert.NotSame(inbox, second.ServiceProvider.GetRequiredService<IInbox<InboxConsumer>>());
        var deadLetters = first.ServiceProvider.GetRequiredService<
            IInboxDeadLetters<InboxConsumer>
        >();
        Assert.Same(
            deadLetters,
            first.ServiceProvider.GetRequiredService<IInboxDeadLetters<InboxConsumer>>()
        );
        Assert.NotSame(
            deadLetters,
            second.ServiceProvider.GetRequiredService<IInboxDeadLetters<InboxConsumer>>()
        );
    }

    // The registration applies the shared retry-delay rule (StorageRulesTests) to its default.
    [Fact]
    public void ANegativeDefaultRetryDelayIsRejectedAtRegistration() =>
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new ServiceCollection().AddPostgresInboxProcessor<InboxConsumer>(
                Inbox,
                new(TimeSpan.FromTicks(-1))
            )
        );

    [Fact]
    public void ASecondProcessorForOneContextRejectsInsteadOfDroppingItsOptions()
    {
        var services = new ServiceCollection();
        services.AddPostgresInboxProcessor<InboxConsumer>(Inbox, new(TimeSpan.FromSeconds(1)));
        var failure = Assert.Throws<InvalidOperationException>(() =>
            services.AddPostgresInboxProcessor<InboxConsumer>(Inbox, new(TimeSpan.FromSeconds(2)))
        );
        Assert.Equal("An inbox processor is already registered for this store.", failure.Message);
        Assert.Single(services, item => item.ServiceType == typeof(IInboxProcessor<InboxConsumer>));
    }

    [Fact]
    public async Task AmbientTransactionsRejectIntakeAndProcessingBeforeAnyWork()
    {
        string connection = await DatabaseAsync(fixture);
        await using var provider = Provider(connection);
        await using var scope = provider.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<InboxConsumer>();
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        using (var ambient = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                scope
                    .ServiceProvider.GetRequiredService<IInbox<InboxConsumer>>()
                    .ReceiveAsync(transaction.GetDbTransaction(), "render", Message(), Token)
            );
            await using var fresh = provider.CreateAsyncScope();
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                fresh.ServiceProvider.ProcessNextAsync<InboxConsumer>("render", Token)
            );
        }
        await transaction.RollbackAsync(Token);
    }

    public sealed class InboxOnlyConsumer(DbContextOptions<InboxOnlyConsumer> options)
        : DbContext(options)
    {
        internal static StorageTable Inbox { get; } = new("second", "inbox");

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.MapInboxRows(Inbox.Schema, Inbox.Name);
            modelBuilder.Entity<HandledItem>().ToTable("handled", "second").HasKey(row => row.Id);
        }
    }

    public sealed class OtherHandler(InboxOnlyConsumer database)
        : EfInboxHandler<InboxOnlyConsumer>(database)
    {
        protected override Task HandleAsync(
            IncomingMessage message,
            System.Data.Common.DbTransaction transaction,
            CancellationToken cancellationToken
        )
        {
            Database.Add(new HandledItem { Id = message.MessageId, Value = 42 });
            return Task.CompletedTask;
        }
    }
}
