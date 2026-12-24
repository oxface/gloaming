using System.Collections.Concurrent;
using System.Transactions;
using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Messaging.Hosting;
using Gloaming.Messaging.Postgres;
using Gloaming.Messaging.TestSupport;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using static Gloaming.Messaging.OutboxPostgres.IntegrationTests.OutboxProof;

namespace Gloaming.Messaging.OutboxPostgres.IntegrationTests;

public sealed class RegistrationTests(PostgreSqlFixture postgres)
{
    [Fact]
    public async Task PolicyAndDeadLetterRegistrations_WithoutADispatcher_AreScopedAndRejectASecondPolicy()
    {
        var services = new ServiceCollection();
        services.AddDbContext<OutboxConsumer>(options =>
            options.UseNpgsql("Host=not-opened;Database=unused;Username=unused")
        );
        services.AddOutboxFailurePolicy<OutboxConsumer, RegisteredPolicy>();
        Assert.Throws<InvalidOperationException>(() =>
            services.AddOutboxFailurePolicy<OutboxConsumer, RegisteredPolicy>()
        );
        services.AddPostgresOutboxDeadLetters<OutboxConsumer>(Table);
        await using var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );
        await using var first = provider.CreateAsyncScope();
        await using var second = provider.CreateAsyncScope();
        Assert.Same(
            first.ServiceProvider.GetRequiredService<IOutboxDeadLetters<OutboxConsumer>>(),
            first.ServiceProvider.GetRequiredService<IOutboxDeadLetters<OutboxConsumer>>()
        );
        Assert.NotSame(
            first.ServiceProvider.GetRequiredService<IOutboxDeadLetters<OutboxConsumer>>(),
            second.ServiceProvider.GetRequiredService<IOutboxDeadLetters<OutboxConsumer>>()
        );
        Assert.NotSame(
            first.ServiceProvider.GetRequiredService<IOutboxFailurePolicy<OutboxConsumer>>(),
            second.ServiceProvider.GetRequiredService<IOutboxFailurePolicy<OutboxConsumer>>()
        );
        Assert.Null(first.ServiceProvider.GetService<IOutboxDispatcher<OutboxConsumer>>());
        Assert.Null(first.ServiceProvider.GetService<IOutbox<OutboxConsumer>>());
        Assert.Empty(provider.GetServices<IHostedService>());
    }

    [Fact]
    public async Task PayloadBudget_GivenAtRegistration_IsAppliedToEnqueue()
    {
        var services = new ServiceCollection();
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            services.AddPostgresOutbox<OutboxConsumer>(Table, 0)
        );
        services.AddPostgresOutbox<OutboxConsumer>(Table, 8);
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        using var payload = System.Text.Json.JsonDocument.Parse("[\"12345\"]");

        // The budget is checked before the transaction is used.
        var refused = await Assert.ThrowsAsync<System.Text.Json.JsonException>(() =>
            scope
                .ServiceProvider.GetRequiredService<IOutbox<OutboxConsumer>>()
                .EnqueueAsync(
                    new UnusedTransaction(),
                    new(Guid.NewGuid(), "route", "name", 1, payload.RootElement),
                    TestContext.Current.CancellationToken
                )
        );
        Assert.Equal("The message payload exceeds 8 bytes of JSON text.", refused.Message);
    }

    [Fact]
    public void Outbox_WithoutARegisteredContext_ResolvesAsScoped()
    {
        var services = new ServiceCollection();
        services.AddPostgresOutbox<OutboxConsumer>(Table);
        using var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );
        using var first = provider.CreateScope();
        using var second = provider.CreateScope();

        var outbox = first.ServiceProvider.GetRequiredService<IOutbox<OutboxConsumer>>();
        Assert.Same(outbox, first.ServiceProvider.GetRequiredService<IOutbox<OutboxConsumer>>());
        Assert.NotSame(
            outbox,
            second.ServiceProvider.GetRequiredService<IOutbox<OutboxConsumer>>()
        );
    }

    [Fact]
    public void SecondDispatcher_ForOneContext_IsRejectedOnRegistration()
    {
        var services = new ServiceCollection();
        services.AddPostgresOutboxDispatcher<OutboxConsumer, RecordingPublisher>(
            Table,
            new()
            {
                LeaseDuration = TimeSpan.FromSeconds(30),
                RetryDelay = TimeSpan.Zero,
                RouteKeys = ["first"],
            }
        );
        Assert.Throws<InvalidOperationException>(() =>
            services.AddPostgresOutboxDispatcher<OutboxConsumer, OtherPublisher>(
                Table,
                new()
                {
                    LeaseDuration = TimeSpan.FromSeconds(30),
                    RetryDelay = TimeSpan.Zero,
                    RouteKeys = ["second"],
                }
            )
        );
        Assert.Single(services, item =>
            item.ServiceType == typeof(IOutboxDispatcher<OutboxConsumer>)
        );
        Assert.DoesNotContain(services, item => item.ServiceType == typeof(OtherPublisher));
    }

    public sealed class RegisteredPolicy : IOutboxFailurePolicy<OutboxConsumer>
    {
        public FailureDecision Decide(OutboxFailure failure) =>
            new FailureDecision.DeadLetter("review");
    }

    [Fact]
    public async Task OutboxesOfTwoContexts_WithTheirOwnTablesAndPublishers_StayIndependent()
    {
        string connection = await DatabaseAsync(postgres);
        await MessagingTables.CreateOutboxAsync(connection, OtherModule.Table, Token);
        var services = new ServiceCollection();
        services.AddDbContext<OutboxConsumer>(options => options.UseNpgsql(connection));
        services.AddDbContext<OtherModule>(options => options.UseNpgsql(connection));
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        var firstPublisher = new RecordingPublisher();
        var secondPublisher = new OtherPublisher();
        services.AddScoped(_ => firstPublisher);
        services.AddScoped(_ => secondPublisher);
        services.AddPostgresOutbox<OutboxConsumer>(Table);
        services.AddPostgresOutbox<OtherModule>(OtherModule.Table);
        services.AddPostgresOutboxDispatcher<OutboxConsumer, RecordingPublisher>(
            Table,
            new() { LeaseDuration = TimeSpan.FromSeconds(30), RetryDelay = TimeSpan.Zero }
        );
        services.AddPostgresOutboxDispatcher<OtherModule, OtherPublisher>(
            OtherModule.Table,
            new() { LeaseDuration = TimeSpan.FromMinutes(1), RetryDelay = TimeSpan.FromSeconds(2) }
        );
        services.AddScoped<
            IOutboxConnectionSource<OutboxConsumer>,
            EfOutboxConnectionSource<OutboxConsumer>
        >();
        services.AddOutboxWorker<OutboxConsumer>(
            new()
            {
                IdleDelay = TimeSpan.FromMilliseconds(10),
                FailureDelay = TimeSpan.FromMilliseconds(20),
            }
        );
        services.AddScoped<
            IOutboxConnectionSource<OtherModule>,
            EfOutboxConnectionSource<OtherModule>
        >();
        services.AddOutboxWorker<OtherModule>(
            new()
            {
                IdleDelay = TimeSpan.FromMilliseconds(20),
                FailureDelay = TimeSpan.FromMilliseconds(30),
            }
        );
        await using var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );
        var firstMessage = Message();
        var secondMessage = Message();
        await using (var scope = provider.CreateAsyncScope())
        {
            Assert.Null(scope.ServiceProvider.GetService<IMessagePublisher>());
            var first = scope.ServiceProvider.GetRequiredService<OutboxConsumer>();
            await using (var transaction = await first.Database.BeginTransactionAsync(Token))
            {
                await scope
                    .ServiceProvider.GetRequiredService<IOutbox<OutboxConsumer>>()
                    .EnqueueAsync(transaction.GetDbTransaction(), firstMessage, Token);
                await first.SaveChangesAsync(Token);
                await transaction.CommitAsync(Token);
            }
            var second = scope.ServiceProvider.GetRequiredService<OtherModule>();
            await using var otherTransaction = await second.Database.BeginTransactionAsync(Token);
            await scope
                .ServiceProvider.GetRequiredService<IOutbox<OtherModule>>()
                .EnqueueAsync(otherTransaction.GetDbTransaction(), secondMessage, Token);
            await second.SaveChangesAsync(Token);
            await otherTransaction.CommitAsync(Token);
        }
        await using (var scope = provider.CreateAsyncScope())
        {
            Assert.Equal(
                OutboxDispatchResult.Published,
                await scope.ServiceProvider.DispatchNextAsync<OtherModule>(Token)
            );
            Assert.Empty(firstPublisher.Messages);
            Assert.Equal(
                secondMessage.MessageId,
                Assert.Single(secondPublisher.Messages).MessageId
            );
            Assert.Equal(
                OutboxDispatchResult.Published,
                await scope.ServiceProvider.DispatchNextAsync<OutboxConsumer>(Token)
            );
            Assert.Equal(firstMessage.MessageId, Assert.Single(firstPublisher.Messages).MessageId);
        }
        // The same independently bound dispatchers also work through two optional host registrations.
        await using (var scope = provider.CreateAsyncScope())
        {
            var first = scope.ServiceProvider.GetRequiredService<OutboxConsumer>();
            await using var firstTransaction = await first.Database.BeginTransactionAsync(Token);
            await scope
                .ServiceProvider.GetRequiredService<IOutbox<OutboxConsumer>>()
                .EnqueueAsync(firstTransaction.GetDbTransaction(), Message(), Token);
            await first.SaveChangesAsync(Token);
            await firstTransaction.CommitAsync(Token);
            var second = scope.ServiceProvider.GetRequiredService<OtherModule>();
            await using var secondTransaction = await second.Database.BeginTransactionAsync(Token);
            await scope
                .ServiceProvider.GetRequiredService<IOutbox<OtherModule>>()
                .EnqueueAsync(secondTransaction.GetDbTransaction(), Message(), Token);
            await second.SaveChangesAsync(Token);
            await secondTransaction.CommitAsync(Token);
        }
        var workers = provider.GetServices<IHostedService>().ToArray();
        Assert.Equal(2, workers.Length);
        try
        {
            foreach (var worker in workers)
                await worker.StartAsync(Token);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            while (true)
            {
                await using var scope = provider.CreateAsyncScope();
                int first = await scope
                    .ServiceProvider.GetRequiredService<OutboxConsumer>()
                    .Set<OutboxRow>()
                    .CountAsync(row => row.DispatchedAt != null, timeout.Token);
                int second = await scope
                    .ServiceProvider.GetRequiredService<OtherModule>()
                    .Set<OutboxRow>()
                    .CountAsync(row => row.DispatchedAt != null, timeout.Token);
                if (first == 2 && second == 2)
                    break;
                await Task.Delay(10, timeout.Token);
            }
        }
        finally
        {
            foreach (var worker in workers)
                await worker.StopAsync(Token).WaitAsync(TimeSpan.FromSeconds(10), Token);
        }
        Assert.Equal(2, firstPublisher.Messages.Count);
        Assert.Equal(2, secondPublisher.Messages.Count);
    }

    [Fact]
    public async Task Dispatch_WithACallerOrAmbientTransaction_IsRejectedBeforePublication()
    {
        string connection = await DatabaseAsync(postgres);
        await EnqueueAsync(connection);
        await using var context = Context(connection);
        var publisher = new RecordingPublisher();
        await using (var transaction = await context.Database.BeginTransactionAsync(Token))
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                Dispatcher(context, publisher).DispatchNextAsync(Token)
            );
        using (var ambient = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                Dispatcher(context, publisher).DispatchNextAsync(Token)
            );
        Assert.Empty(publisher.Messages);
    }

    // A table identity PostgreSQL cannot hold and invalid options fail at registration, before
    // any database is contacted.
    [Fact]
    public void DispatcherRegistration_WithAnInvalidTableOrLease_IsRejectedAndAddsNothing()
    {
        var services = new ServiceCollection();
        Assert.Throws<ArgumentException>(() =>
            services.AddPostgresOutboxDispatcher<OutboxConsumer, RecordingPublisher>(
                new StorageTable("messages", new string('q', 64)),
                new() { LeaseDuration = TimeSpan.FromSeconds(1), RetryDelay = TimeSpan.Zero }
            )
        );
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            services.AddPostgresOutboxDispatcher<OutboxConsumer, RecordingPublisher>(
                Table,
                new() { LeaseDuration = TimeSpan.Zero, RetryDelay = TimeSpan.Zero }
            )
        );
        Assert.Empty(services);
    }
}

public sealed class OtherModule(DbContextOptions<OtherModule> options) : DbContext(options)
{
    internal static readonly StorageTable Table = new("Other Module", "Quoted Queue");

    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
        modelBuilder.MapOutboxRows(Table.Schema, Table.Name);
}

public sealed class OtherPublisher : IMessagePublisher
{
    public ConcurrentQueue<OutgoingMessage> Messages { get; } = new();

    public Task PublishAsync(OutgoingMessage message, CancellationToken cancellationToken)
    {
        Messages.Enqueue(message);
        return Task.CompletedTask;
    }
}
