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
using Npgsql;
using static Gloaming.Messaging.OutboxPostgres.IntegrationTests.OutboxProof;
using static Gloaming.Messaging.OutboxPostgres.IntegrationTests.OutboxRecoveryProof;

namespace Gloaming.Messaging.OutboxPostgres.IntegrationTests;

[Collection("Outbox telemetry")]
public sealed class CompletionSupervisionTests(PostgreSqlFixture postgres)
{
    // The worker's fault is the outcome; how a host reacts to a faulted BackgroundService is
    // .NET's BackgroundServiceExceptionBehavior and is not proven here.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnconfirmedCompletionFaultsTheWorker(bool commitResponseLost)
    {
        string connection = await DatabaseAsync(postgres);
        var message = await EnqueueAsync(connection);
        if (!commitResponseLost)
            await SqlAsync(
                connection,
                "ALTER TABLE messages.pending ADD CONSTRAINT completion_unavailable CHECK (dispatched_at IS NULL)"
            );

        var services = new ServiceCollection();
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        await using var lostResponse = LostCommitProxy.Start(connection, 2);
        services.AddDbContext<OutboxConsumer>(options =>
            options.UseNpgsql(commitResponseLost ? lostResponse.ConnectionString : connection)
        );
        var publisher = new RecordingPublisher();
        services.AddSingleton(publisher);
        services.AddSingleton<IOutboxFailurePolicy<OutboxConsumer>>(
            new Policy(_ =>
                throw new InvalidOperationException("Completion must not invoke policy")
            )
        );
        services.AddPostgresOutboxDispatcher<OutboxConsumer, RecordingPublisher>(
            Table,
            new(TimeSpan.FromSeconds(30), TimeSpan.Zero)
        );
        services.AddScoped<
            IOutboxConnectionSource<OutboxConsumer>,
            EfOutboxConnectionSource<OutboxConsumer>
        >();
        services.AddOutboxWorker<OutboxConsumer>(
            new(TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10))
        );
        await using var provider = services.BuildServiceProvider();
        var worker = Assert.IsAssignableFrom<BackgroundService>(
            Assert.Single(provider.GetServices<IHostedService>())
        );
        await worker.StartAsync(Token);
        try
        {
            var error = await Assert.ThrowsAsync<OutboxCompletionException>(() =>
                worker.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(10), Token)
            );
            Assert.Equal(message.MessageId, error.MessageId);
            if (commitResponseLost)
                Assert.IsAssignableFrom<NpgsqlException>(error.InnerException);
            else
                Assert.Equal(
                    PostgresErrorCodes.CheckViolation,
                    Assert.IsType<PostgresException>(error.InnerException).SqlState
                );
        }
        finally
        {
            await worker.StopAsync(Token).WaitAsync(TimeSpan.FromSeconds(10), Token);
        }

        Assert.Equal(message.MessageId, Assert.Single(publisher.Messages).MessageId);
        var row = await ReadAsync(connection, message.MessageId);
        Assert.Equal(1, row.Attempts);
        Assert.Equal(commitResponseLost ? 2 : 1, row.Revision);
        Assert.Equal(0, row.FailureCount);
        Assert.Equal(0, row.FailuresSinceRedrive);
        Assert.Null(row.LastFailedAt);
        Assert.Null(row.LastFailureCode);
        Assert.Null(row.DeadLetteredAt);
        Assert.Equal(commitResponseLost, row.DispatchedAt is not null);
        Assert.Equal(!commitResponseLost, row.LeaseToken is not null);
        Assert.Equal(
            OutboxRetryResult.NotApplied,
            await StoreAsync(connection, store =>
                store.RetryAsync("exports", message.MessageId, row.Revision, Token)
            )
        );
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BlockedCompletionIgnoresCancellationAndRetainsItsStageOnBackendDeath(
        bool backendDies
    )
    {
        string connection = await DatabaseAsync(postgres);
        var message = await EnqueueAsync(connection);
        await using var barrier = new NpgsqlConnection(connection);
        await barrier.OpenAsync(Token);
        NpgsqlTransaction? locked = null;
        var publisher = new RecordingPublisher
        {
            OnPublish = async (_, token) =>
            {
                locked = await barrier.BeginTransactionAsync(token);
                await using var command = new NpgsqlCommand(
                    "SELECT message_id FROM messages.pending FOR UPDATE",
                    barrier,
                    locked
                );
                await command.ExecuteScalarAsync(token);
            },
        };
        string named = new NpgsqlConnectionStringBuilder(connection)
        {
            ApplicationName = "blocked-completion",
        }.ConnectionString;
        await using var database = Context(named);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        using var telemetry = new MessagingTelemetryProbe();
        var attempt = RegisteredDispatcher
            .Create(
                database,
                publisher,
                new(TimeSpan.FromSeconds(30), TimeSpan.Zero),
                failurePolicy: Stop
            )
            .DispatchNextAsync(cancellation.Token);
        try
        {
            await WaitAsync(
                connection,
                "SELECT EXISTS (SELECT 1 FROM pg_stat_activity WHERE datname = current_database() AND application_name = 'blocked-completion' AND cardinality(pg_blocking_pids(pid)) > 0)"
            );
            if (backendDies)
            {
                Assert.True(
                    await ScalarAsync(
                        connection,
                        "SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = current_database() AND application_name = 'blocked-completion'"
                    )
                );
                var error = await Assert.ThrowsAsync<OutboxCompletionException>(() => attempt);
                Assert.Equal(message.MessageId, error.MessageId);
                Assert.IsAssignableFrom<NpgsqlException>(error.InnerException);
            }
            else
            {
                // The publication already happened. Cancelling cannot undo it, so completion
                // waits for the lock instead of turning a known outcome into an uncertain one.
                await cancellation.CancelAsync();
                await locked!.DisposeAsync();
                Assert.Equal(OutboxDispatchResult.Published, await attempt);
            }

            string outcome = backendDies ? "failed" : "published";
            Assert.Equal(
                outcome,
                Assert.Single(telemetry.Spans).GetTagItem("gloaming.messaging.result")
            );
            Assert.All(telemetry.Metrics, metric => Assert.Equal(outcome, metric.Result));
        }
        finally
        {
            if (locked is not null)
                await locked.DisposeAsync();
        }

        var row = await ReadAsync(connection, message.MessageId);
        Assert.Equal(1, row.Attempts);
        Assert.Equal(0, row.FailureCount);
        if (!backendDies)
        {
            Assert.NotNull(row.DispatchedAt);
            Assert.Null(row.LeaseToken);
            Assert.Single(publisher.Messages);
            return;
        }

        Assert.Null(row.DispatchedAt);
        Assert.Null(row.DeadLetteredAt);
        Assert.NotNull(row.LeaseToken);
        await ExpireAsync(connection);
        publisher.OnPublish = null;
        await using var successor = Context(connection);
        Assert.Equal(
            OutboxDispatchResult.Published,
            await Dispatcher(successor, publisher).DispatchNextAsync(Token)
        );
        Assert.All(publisher.Messages, delivered =>
            Assert.Equal(message.MessageId, delivered.MessageId)
        );
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WorkerShutdownDuringBlockedCompletionWaitsAndNamesAnUnconfirmedMessage(
        bool backendDies
    )
    {
        string connection = await DatabaseAsync(postgres);
        var message = await EnqueueAsync(connection);
        await using var barrier = new NpgsqlConnection(connection);
        await barrier.OpenAsync(Token);
        NpgsqlTransaction? locked = null;
        var publisher = new RecordingPublisher
        {
            OnPublish = async (_, token) =>
            {
                locked = await barrier.BeginTransactionAsync(token);
                await using var command = new NpgsqlCommand(
                    "SELECT message_id FROM messages.pending FOR UPDATE",
                    barrier,
                    locked
                );
                await command.ExecuteScalarAsync(token);
            },
        };
        string named = new NpgsqlConnectionStringBuilder(connection)
        {
            ApplicationName = "shutdown-completion",
        }.ConnectionString;
        var logs = new RecordingLogs();
        var services = new ServiceCollection();
        logs.Install(services);
        services.AddDbContext<OutboxConsumer>(options => options.UseNpgsql(named));
        services.AddSingleton(publisher);
        services.AddPostgresOutboxDispatcher<OutboxConsumer, RecordingPublisher>(
            Table,
            new(TimeSpan.FromSeconds(30), TimeSpan.Zero)
        );
        services.AddScoped<
            IOutboxConnectionSource<OutboxConsumer>,
            EfOutboxConnectionSource<OutboxConsumer>
        >();
        services.AddOutboxWorker<OutboxConsumer>(
            new(TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10))
        );
        await using var provider = services.BuildServiceProvider();
        var worker = Assert.IsAssignableFrom<BackgroundService>(
            Assert.Single(provider.GetServices<IHostedService>())
        );
        await worker.StartAsync(Token);
        try
        {
            await WaitAsync(
                connection,
                "SELECT EXISTS (SELECT 1 FROM pg_stat_activity WHERE datname = current_database() AND application_name = 'shutdown-completion' AND cardinality(pg_blocking_pids(pid)) > 0)"
            );
            var stop = worker.StopAsync(Token);
            if (backendDies)
                Assert.True(
                    await ScalarAsync(
                        connection,
                        "SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = current_database() AND application_name = 'shutdown-completion'"
                    )
                );
            else
                await locked!.DisposeAsync();
            await stop.WaitAsync(TimeSpan.FromSeconds(10), Token);
            Assert.True(worker.ExecuteTask!.IsCompletedSuccessfully);
        }
        finally
        {
            if (locked is not null)
                await locked.DisposeAsync();
            await worker.StopAsync(Token);
        }

        Assert.Single(publisher.Messages);
        var row = await ReadAsync(connection, message.MessageId);
        Assert.Equal(0, row.FailureCount);
        Assert.Equal(!backendDies, row.DispatchedAt is not null);
        Assert.Equal(backendDies, row.LeaseToken is not null);
        // A message that may publish again after expiry is named even at shutdown.
        var alerts = logs.Alerts();
        if (backendDies)
            Assert.True(Assert.Single(alerts).Names(message.MessageId));
        else
            Assert.Empty(alerts);
    }
}
