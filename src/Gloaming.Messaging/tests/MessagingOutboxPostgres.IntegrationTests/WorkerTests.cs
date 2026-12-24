using System.Collections.Concurrent;
using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Messaging.Hosting;
using Gloaming.Messaging.Postgres;
using Gloaming.Messaging.TestSupport;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using static Gloaming.Messaging.OutboxPostgres.IntegrationTests.OutboxProof;

namespace Gloaming.Messaging.OutboxPostgres.IntegrationTests;

public sealed class WorkerTests(PostgreSqlFixture postgres)
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OutboxWorker_AfterAPublicationFailureOrClaimLoss_PublishesAgainInAFreshScope(
        bool claimLost
    )
    {
        string connection = await DatabaseAsync(postgres);
        var message = await EnqueueAsync(connection);
        var accepted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var contexts = new ConcurrentQueue<Guid>();
        int attempts = 0;
        var services = Services(connection);
        services.AddScoped(provider => new RecordingPublisher
        {
            OnPublish = async (_, _) =>
            {
                contexts.Enqueue(
                    provider.GetRequiredService<OutboxConsumer>().ContextId.InstanceId
                );
                if (Interlocked.Increment(ref attempts) == 1)
                {
                    if (claimLost)
                    {
                        await SupersedeAsync(connection);
                        return;
                    }

                    throw new IOException("first publication fails");
                }

                accepted.TrySetResult();
            },
        });
        services.AddPostgresOutboxDispatcher<OutboxConsumer, RecordingPublisher>(
            Table,
            new() { LeaseDuration = TimeSpan.FromSeconds(30), RetryDelay = TimeSpan.Zero }
        );
        Assert.DoesNotContain(services, descriptor =>
            descriptor.ServiceType == typeof(IHostedService)
        );
        services.AddScoped<
            IOutboxConnectionSource<OutboxConsumer>,
            EfOutboxConnectionSource<OutboxConsumer>
        >();
        services.AddOutboxWorker<OutboxConsumer>(
            new()
            {
                IdleDelay = TimeSpan.FromMilliseconds(10),
                FailureDelay = TimeSpan.FromMilliseconds(10),
            }
        );
        await using var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );
        var worker = Assert.Single(provider.GetServices<IHostedService>());
        await worker.StartAsync(Token);
        try
        {
            await accepted.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            while (true)
            {
                await using var fresh = Context(connection);
                if (
                    (await fresh.Set<OutboxRow>().SingleAsync(timeout.Token)).DispatchedAt
                    is not null
                )
                    break;
                await Task.Delay(10, timeout.Token);
            }
        }
        finally
        {
            await worker.StopAsync(Token).WaitAsync(TimeSpan.FromSeconds(10), Token);
        }
        Assert.Equal(2, attempts);
        Assert.Equal(2, contexts.Distinct().Count());
        await using var read = Context(connection);
        Assert.Equal(
            claimLost ? 0 : 1,
            (await read.Set<OutboxRow>().SingleAsync(Token)).FailureCount
        );
        Assert.Equal(message.MessageId, (await read.Set<OutboxRow>().SingleAsync(Token)).MessageId);
    }

    [Fact]
    public async Task OutboxWorker_StoppedDuringPublication_CancelsItAndLeavesTheClaimReclaimable()
    {
        string connection = await DatabaseAsync(postgres);
        await EnqueueAsync(connection);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var services = Services(connection);
        services.AddScoped(_ => new RecordingPublisher
        {
            OnPublish = async (_, token) =>
            {
                entered.SetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            },
        });
        services.AddPostgresOutboxDispatcher<OutboxConsumer, RecordingPublisher>(
            Table,
            new() { LeaseDuration = TimeSpan.FromSeconds(30), RetryDelay = TimeSpan.Zero }
        );
        services.AddScoped<
            IOutboxConnectionSource<OutboxConsumer>,
            EfOutboxConnectionSource<OutboxConsumer>
        >();
        services.AddOutboxWorker<OutboxConsumer>(
            new()
            {
                IdleDelay = TimeSpan.FromMilliseconds(10),
                FailureDelay = TimeSpan.FromMilliseconds(10),
            }
        );
        await using var provider = services.BuildServiceProvider();
        var worker = Assert.Single(provider.GetServices<IHostedService>());
        await worker.StartAsync(Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        await worker.StopAsync(Token).WaitAsync(TimeSpan.FromSeconds(10), Token);
        await using var fresh = Context(connection);
        var row = await fresh.Set<OutboxRow>().SingleAsync(Token);
        Assert.Null(row.DispatchedAt);
        Assert.NotNull(row.LeaseToken);
        await ExpireAsync(connection);
        Assert.Equal(
            OutboxDispatchResult.Published,
            await Dispatcher(fresh, new()).DispatchNextAsync(Token)
        );
    }

    [Fact]
    public async Task OutboxWorker_AfterARecordedFailure_LogsItOnceAndPublishesTheNextMessageWithoutTheFailureDelay()
    {
        string connection = await DatabaseAsync(postgres);
        var failing = await EnqueueAsync(connection);
        var publishable = await EnqueueAsync(connection);
        var logs = new RecordingLogs();
        var services = Services(connection);
        logs.Install(services);
        var publisher = new RecordingPublisher
        {
            OnPublish = (message, _) =>
                message.MessageId == failing.MessageId
                    ? throw new IOException("delivery withheld")
                    : Task.CompletedTask,
        };
        services.AddSingleton(publisher);
        services.AddSingleton<IOutboxFailurePolicy<OutboxConsumer>>(
            new OutboxRecoveryProof.Policy(_ => new FailureDecision.RetryAfter(
                TimeSpan.FromMinutes(1),
                "withheld"
            ))
        );
        services.AddPostgresOutboxDispatcher<OutboxConsumer, RecordingPublisher>(
            Table,
            new() { LeaseDuration = TimeSpan.FromSeconds(30), RetryDelay = TimeSpan.Zero }
        );
        // A failure delay longer than the proof's deadline: the lane must not wait for it.
        services.AddScoped<
            IOutboxConnectionSource<OutboxConsumer>,
            EfOutboxConnectionSource<OutboxConsumer>
        >();
        services.AddOutboxWorker<OutboxConsumer>(
            new()
            {
                IdleDelay = TimeSpan.FromMilliseconds(10),
                FailureDelay = TimeSpan.FromSeconds(30),
            }
        );
        await using var provider = services.BuildServiceProvider();
        var worker = Assert.Single(provider.GetServices<IHostedService>());
        await worker.StartAsync(Token);
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(5));
            while (
                (
                    await OutboxRecoveryProof.ReadAsync(connection, publishable.MessageId)
                ).DispatchedAt
                    is null
            )
                await Task.Delay(10, deadline.Token);
        }
        finally
        {
            await worker.StopAsync(Token).WaitAsync(TimeSpan.FromSeconds(10), Token);
        }

        Assert.Equal(
            [failing.MessageId, publishable.MessageId],
            publisher.Messages.Select(message => message.MessageId)
        );
        Assert.True(Assert.Single(logs.Alerts()).Names(failing.MessageId));
        var row = await OutboxRecoveryProof.ReadAsync(connection, failing.MessageId);
        Assert.Equal(1, row.FailureCount);
        Assert.Equal("withheld", row.LastFailureCode);
    }

    [Fact]
    public async Task OutboxWorker_WithoutAContextOrDispatcher_IsRejectedOnStartup()
    {
        var services = new ServiceCollection();
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddScoped<
            IOutboxConnectionSource<OutboxConsumer>,
            EfOutboxConnectionSource<OutboxConsumer>
        >();
        services.AddOutboxWorker<OutboxConsumer>(
            new() { IdleDelay = TimeSpan.FromSeconds(1), FailureDelay = TimeSpan.FromSeconds(1) }
        );
        await using var provider = services.BuildServiceProvider();
        var worker = Assert.Single(provider.GetServices<IHostedService>());
        await Assert.ThrowsAsync<InvalidOperationException>(() => worker.StartAsync(Token));
    }

    [Fact]
    public async Task OutboxWorker_WithoutAConnectionSource_IsRejectedOnStartup()
    {
        string connection = await DatabaseAsync(postgres);
        var services = Services(connection);
        services.AddPostgresOutboxDispatcher<OutboxConsumer, RecordingPublisher>(
            Table,
            new() { LeaseDuration = TimeSpan.FromSeconds(30), RetryDelay = TimeSpan.Zero }
        );
        services.AddOutboxWorker<OutboxConsumer>(
            new() { IdleDelay = TimeSpan.FromSeconds(1), FailureDelay = TimeSpan.FromSeconds(1) }
        );
        await using var provider = services.BuildServiceProvider();
        var worker = Assert.Single(provider.GetServices<IHostedService>());
        var missing = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            worker.StartAsync(Token)
        );
        Assert.Contains(
            nameof(IOutboxConnectionSource<>),
            missing.Message,
            StringComparison.Ordinal
        );
    }

    // Both workers take the one options record and apply the same bounds.
    [Theory]
    [InlineData(0, 1, false)]
    [InlineData(-1, 1, false)]
    [InlineData(int.MaxValue + 1L, 1, false)]
    [InlineData(1, 0, false)]
    [InlineData(1, -1, false)]
    [InlineData(1, int.MaxValue + 1L, false)]
    [InlineData(1, 1, true)]
    [InlineData(int.MaxValue, int.MaxValue, true)]
    public void WorkerPollingDelay_OnRegistration_IsAdmittedOnlyIfPositiveAndWithinTaskDelayBounds(
        long idleMilliseconds,
        long failureMilliseconds,
        bool admitted
    )
    {
        var options = new WorkerPollingOptions
        {
            IdleDelay = TimeSpan.FromMilliseconds(idleMilliseconds),
            FailureDelay = TimeSpan.FromMilliseconds(failureMilliseconds),
        };
        Action<IServiceCollection>[] registrations =
        [
            services => services.AddOutboxWorker<OutboxConsumer>(options),
            services => services.AddInboxWorker<OutboxConsumer>("render", options),
        ];

        foreach (var register in registrations)
        {
            var services = new ServiceCollection();
            if (!admitted)
            {
                var error = Assert.Throws<ArgumentOutOfRangeException>(() => register(services));
                Assert.Equal("options", error.ParamName);
                Assert.Empty(services);
                continue;
            }

            register(services);
            Assert.Equal(typeof(IHostedService), Assert.Single(services).ServiceType);
        }
    }

    private static ServiceCollection Services(string connection)
    {
        var services = new ServiceCollection();
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddDbContext<OutboxConsumer>(options => options.UseNpgsql(connection));
        return services;
    }
}
