using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Messaging.Hosting;
using Gloaming.Messaging.TestSupport;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using static Gloaming.Messaging.InboxPostgres.IntegrationTests.InboxProof;

namespace Gloaming.Messaging.InboxPostgres.IntegrationTests;

public sealed class HostingTests(PostgreSqlFixture fixture)
{
    [Fact]
    public async Task InboxWorker_AddedExplicitly_RetriesAFailedDeliveryInAFreshScope()
    {
        string connection = await DatabaseAsync(fixture);
        int attempts = 0;
        var scenario = new HandlerScenario
        {
            OnHandle = (database, message, _) =>
            {
                if (Interlocked.Increment(ref attempts) == 1)
                    throw new IOException("first handling failed");
                database.Add(new HandledItem { Id = message.MessageId, Value = 7 });
                return Task.CompletedTask;
            },
        };
        var services = Services(connection, scenario);
        Assert.DoesNotContain(services, item => item.ServiceType == typeof(IHostedService));
        services.AddScoped<
            IInboxTransactionSource<InboxConsumer>,
            EfInboxTransactionSource<InboxConsumer>
        >();
        services.AddInboxWorker<InboxConsumer>(
            "render",
            new(TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10))
        );
        await using var provider = services.BuildServiceProvider();
        await ReceiveAsync(provider, Message());
        var worker = Assert.Single(provider.GetServices<IHostedService>());
        await worker.StartAsync(Token);
        try
        {
            await WaitAsync(async () =>
            {
                await using var read = Context(connection);
                var row = await read.Set<InboxRow>().SingleAsync(Token);
                return row.AvailableAt > row.ReceivedAt.AddSeconds(5);
            });
            await ReadyAsync(connection);
            await WaitAsync(async () =>
            {
                await using var read = Context(connection);
                return await read.Set<InboxRow>().AnyAsync(row => row.ProcessedAt != null, Token);
            });
        }
        finally
        {
            await worker.StopAsync(Token).WaitAsync(TimeSpan.FromSeconds(10), Token);
        }
        Assert.Equal(2, attempts);
        Assert.Equal(2, scenario.Contexts.Distinct().Count());
    }

    [Fact]
    public async Task InboxWorker_AfterARecordedFailure_LogsItOnceAndProcessesTheNextDeliveryWithoutTheFailureDelay()
    {
        string connection = await DatabaseAsync(fixture);
        var failing = Message();
        var processable = Message();
        var scenario = new HandlerScenario
        {
            OnHandle = (database, message, _) =>
            {
                if (message.MessageId == failing.MessageId)
                    throw new IOException("handling refused");
                database.Add(new HandledItem { Id = message.MessageId, Value = 7 });
                return Task.CompletedTask;
            },
        };
        var logs = new RecordingLogs();
        var services = Services(connection, scenario);
        logs.Install(services);
        // A failure delay longer than the proof's deadline: the lane must not wait for it.
        services.AddScoped<
            IInboxTransactionSource<InboxConsumer>,
            EfInboxTransactionSource<InboxConsumer>
        >();
        services.AddInboxWorker<InboxConsumer>(
            "render",
            new(TimeSpan.FromMilliseconds(10), TimeSpan.FromSeconds(30))
        );
        await using var provider = services.BuildServiceProvider();
        await ReceiveAsync(provider, failing);
        await ReceiveAsync(provider, processable);
        var worker = Assert.Single(provider.GetServices<IHostedService>());
        await worker.StartAsync(Token);
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(5));
            while (true)
            {
                await using var read = Context(connection);
                if (
                    await read.Set<InboxRow>()
                        .AnyAsync(
                            row =>
                                row.MessageId == processable.MessageId && row.ProcessedAt != null,
                            deadline.Token
                        )
                )
                    break;
                await Task.Delay(10, deadline.Token);
            }
        }
        finally
        {
            await worker.StopAsync(Token).WaitAsync(TimeSpan.FromSeconds(10), Token);
        }

        Assert.True(Assert.Single(logs.Alerts()).Names(failing.MessageId));
        await using var fresh = Context(connection);
        var row = await fresh
            .Set<InboxRow>()
            .SingleAsync(item => item.MessageId == failing.MessageId, Token);
        Assert.Equal(1, row.FailureCount);
        Assert.Null(row.ProcessedAt);
    }

    [Fact]
    public async Task InboxHandler_DuplicateOrMissingForASubscription_IsRejectedOnRegistrationOrStartup()
    {
        string connection = await DatabaseAsync(fixture);
        var services = Services(connection);
        Assert.Throws<InvalidOperationException>(() =>
            services.AddInboxHandler<InboxConsumer, LocalHandler>("render")
        );
        services.AddScoped<
            IInboxTransactionSource<InboxConsumer>,
            EfInboxTransactionSource<InboxConsumer>
        >();
        services.AddInboxWorker<InboxConsumer>(
            "not-registered",
            new(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1))
        );
        await using var provider = services.BuildServiceProvider();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            provider.GetRequiredService<IHostedService>().StartAsync(Token)
        );
    }

    [Fact]
    public async Task InboxWorker_WhenItsHandlerCannotBeResolvedAfterStartup_FaultsWithoutRetrying()
    {
        string connection = await DatabaseAsync(fixture);
        var services = Services(connection);
        int resolutions = 0;
        var unavailable = new InvalidOperationException("handler unavailable");
        services.AddKeyedScoped<IInboxHandler<InboxConsumer>>("late", (attemptServices, _) =>
            Interlocked.Increment(ref resolutions) == 1
                ? attemptServices.GetRequiredKeyedService<IInboxHandler<InboxConsumer>>("render")
                : throw unavailable
        );
        services.AddScoped<
            IInboxTransactionSource<InboxConsumer>,
            EfInboxTransactionSource<InboxConsumer>
        >();
        services.AddInboxWorker<InboxConsumer>(
            "late",
            new(TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10))
        );
        await using var provider = services.BuildServiceProvider();
        var worker = Assert.IsAssignableFrom<BackgroundService>(
            Assert.Single(provider.GetServices<IHostedService>())
        );
        await worker.StartAsync(Token);
        try
        {
            var fault = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                worker.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(10), Token)
            );
            Assert.Same(unavailable, fault);
        }
        finally
        {
            await worker.StopAsync(Token).WaitAsync(TimeSpan.FromSeconds(10), Token);
        }

        Assert.Equal(2, resolutions);
    }

    [Fact]
    public async Task InboxWorker_WithoutATransactionSource_IsRejectedOnStartup()
    {
        string connection = await DatabaseAsync(fixture);
        var services = Services(connection);
        services.AddInboxWorker<InboxConsumer>(
            "render",
            new(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1))
        );
        await using var provider = services.BuildServiceProvider();
        var missing = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            provider.GetRequiredService<IHostedService>().StartAsync(Token)
        );
        Assert.Contains(
            nameof(IInboxTransactionSource<>),
            missing.Message,
            StringComparison.Ordinal
        );
    }

    [Fact]
    public async Task ProcessingStep_FromAContextAlreadyInATransaction_IsRejected()
    {
        string connection = await DatabaseAsync(fixture);
        await using var provider = Provider(connection);
        await ReceiveAsync(provider, Message());
        await using var scope = provider.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<InboxConsumer>();
        await using (var transaction = await database.Database.BeginTransactionAsync(Token))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                scope.ServiceProvider.ProcessNextAsync<InboxConsumer>("render", Token)
            );
            await transaction.RollbackAsync(Token);
        }
        await using var fresh = Context(connection);
        Assert.Null((await fresh.Set<InboxRow>().SingleAsync(Token)).ProcessedAt);
    }
}
