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
using static Gloaming.Messaging.OutboxPostgres.Tests.OutboxProof;

namespace Gloaming.Messaging.OutboxPostgres.Tests;

public sealed class RegistrationTests(PostgreSqlFixture postgres)
{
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
}
