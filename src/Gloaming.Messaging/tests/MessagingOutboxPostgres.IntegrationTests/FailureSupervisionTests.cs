using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Messaging.Hosting;
using Gloaming.Messaging.Postgres;
using Gloaming.Messaging.TestSupport;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using static Gloaming.Messaging.OutboxPostgres.IntegrationTests.OutboxProof;
using static Gloaming.Messaging.OutboxPostgres.IntegrationTests.OutboxRecoveryProof;

namespace Gloaming.Messaging.OutboxPostgres.IntegrationTests;

public sealed class FailureSupervisionTests(PostgreSqlFixture postgres)
{
    // Unconfirmed accounting under the host's default StopHost: the worker logs it as critical
    // and keeps dispatching; the message keeps its claim until the lease expires.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OutboxWorker_WhenFailureAccountingFails_LogsCriticalAndKeepsDispatching(
        bool sqlFails
    )
    {
        string connection = await DatabaseAsync(postgres);
        var message = await EnqueueAsync(connection);
        if (sqlFails)
            await SqlAsync(
                connection,
                "ALTER TABLE messages.pending ADD CONSTRAINT reject_accounting CHECK (failure_count = 0)"
            );
        var builder = Host.CreateApplicationBuilder();
        builder.Services.Configure<HostOptions>(options =>
            options.BackgroundServiceExceptionBehavior = BackgroundServiceExceptionBehavior.StopHost
        );
        builder.Services.AddDbContext<OutboxConsumer>(options => options.UseNpgsql(connection));
        int entries = 0;
        var publication = new IOException("publisher unavailable");
        var publisher = new RecordingPublisher
        {
            OnPublish = (published, _) =>
            {
                if (published.MessageId != message.MessageId)
                    return Task.CompletedTask;

                Interlocked.Increment(ref entries);
                throw publication;
            },
        };
        builder.Services.AddSingleton(publisher);
        builder.Services.AddSingleton<IOutboxFailurePolicy<OutboxConsumer>>(
            new Policy(_ =>
                sqlFails
                    ? new FailureDecision.DeadLetter("review")
                    : throw new InvalidOperationException("policy unavailable")
            )
        );
        builder.Services.AddPostgresOutboxDispatcher<OutboxConsumer, RecordingPublisher>(
            Table,
            new() { LeaseDuration = TimeSpan.FromSeconds(30), RetryDelay = TimeSpan.Zero }
        );
        builder.Services.AddScoped<
            IOutboxConnectionSource<OutboxConsumer>,
            EfOutboxConnectionSource<OutboxConsumer>
        >();
        builder.Services.AddOutboxWorker<OutboxConsumer>(
            new()
            {
                IdleDelay = TimeSpan.FromMilliseconds(10),
                FailureDelay = TimeSpan.FromMilliseconds(10),
            }
        );
        var logs = new RecordingLogs();
        logs.Install(builder.Services);
        using var host = builder.Build();
        var stopping = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = host
            .Services.GetRequiredService<IHostApplicationLifetime>()
            .ApplicationStopping.Register(() => stopping.TrySetResult());
        var worker = host
            .Services.GetServices<IHostedService>()
            .OfType<BackgroundService>()
            .Single();
        await host.StartAsync(Token);
        LogEntry critical;
        try
        {
            critical = Assert.Single(await logs.CriticalAsync(1, Token));
            var next = await EnqueueAsync(connection);
            await WaitAsync(
                connection,
                $"SELECT dispatched_at IS NOT NULL FROM messages.pending WHERE message_id = '{next.MessageId}'"
            );
            Assert.False(stopping.Task.IsCompleted);
            Assert.False(worker.ExecuteTask!.IsCompleted);
        }
        finally
        {
            await host.StopAsync(Token);
        }

        Assert.False(worker.ExecuteTask!.IsFaulted);
        var error = Assert.IsType<OutboxFailureAccountingException>(critical.Exception);
        Assert.True(critical.Names(message.MessageId));
        Assert.Equal(message.MessageId, error.MessageId);
        Assert.Same(publication, error.PublicationFailure);
        if (sqlFails)
            Assert.Equal(
                PostgresErrorCodes.CheckViolation,
                Assert.IsType<PostgresException>(error.AccountingFailure).SqlState
            );
        else
            Assert.Equal(
                "policy unavailable",
                Assert.IsType<InvalidOperationException>(error.AccountingFailure).Message
            );

        Assert.Equal(1, entries);
        var row = await ReadAsync(connection, message.MessageId);
        Assert.Equal(1, row.Attempts);
        Assert.Equal(0, row.FailureCount);
        Assert.NotNull(row.LeaseToken);
        Assert.Null(row.DeadLetteredAt);
    }

    [Fact]
    public async Task Dispatcher_BesideOpenFailureAccounting_SkipsThatMessageAndPublishesAnother()
    {
        string connection = await DatabaseAsync(postgres);
        var stopped = await EnqueueAsync(connection);
        await EnqueueAsync(connection);
        await using var barrier = new NpgsqlConnection(connection);
        await barrier.OpenAsync(Token);
        await using (
            var install = new NpgsqlCommand(
                """
                SELECT pg_advisory_lock(280021);
                CREATE FUNCTION messages.hold_accounting() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    IF NEW.failure_count > OLD.failure_count THEN PERFORM pg_advisory_xact_lock(280021); END IF;
                    RETURN NEW;
                END; $$;
                CREATE TRIGGER hold_accounting BEFORE UPDATE ON messages.pending FOR EACH ROW EXECUTE FUNCTION messages.hold_accounting();
                """,
                barrier
            )
        )
            await install.ExecuteNonQueryAsync(Token);
        string accountingConnection = new NpgsqlConnectionStringBuilder(connection)
        {
            ApplicationName = "held-accounting",
        }.ConnectionString;
        var failure = FailAsync(accountingConnection, Stop);
        try
        {
            await WaitAsync(
                connection,
                "SELECT EXISTS (SELECT 1 FROM pg_stat_activity WHERE datname = current_database() AND application_name = 'held-accounting' AND wait_event = 'advisory')"
            );
            await using var successor = Context(connection);
            Assert.Equal(
                OutboxDispatchResult.Published,
                await Dispatcher(successor, new()).DispatchNextAsync(Token)
            );
            Assert.Equal(
                DeadLetterRedriveResult.NotApplied,
                await StoreAsync(connection, store =>
                    store.RetryAsync("exports", stopped.MessageId, 1, Token)
                )
            );
            Assert.Empty(
                (
                    await StoreAsync(connection, store => store.ListAsync("exports", new(), Token))
                ).Items
            );
        }
        finally
        {
            await using var release = new NpgsqlCommand(
                "SELECT pg_advisory_unlock(280021)",
                barrier
            );
            await release.ExecuteNonQueryAsync(Token);
        }

        await failure;
        Assert.NotNull((await ReadAsync(connection, stopped.MessageId)).DeadLetteredAt);
    }

    [Fact]
    public async Task OutboxFailure_CancelledWhileBeingRecorded_IsStillRecorded()
    {
        string connection = await DatabaseAsync(postgres);
        var message = await EnqueueAsync(connection);
        await using var barrier = new NpgsqlConnection(connection);
        await barrier.OpenAsync(Token);
        NpgsqlTransaction? locked = null;
        var publication = new IOException("publisher failed");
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
                throw publication;
            },
        };
        string named = new NpgsqlConnectionStringBuilder(connection)
        {
            ApplicationName = "cancel-accounting",
        }.ConnectionString;
        await using var database = Context(named);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var attempt = RegisteredDispatcher
            .Create(
                database,
                publisher,
                new() { LeaseDuration = TimeSpan.FromSeconds(30), RetryDelay = TimeSpan.Zero },
                failurePolicy: Stop
            )
            .DispatchNextAsync(cancellation.Token);
        try
        {
            await WaitAsync(
                connection,
                "SELECT EXISTS (SELECT 1 FROM pg_stat_activity WHERE datname = current_database() AND application_name = 'cancel-accounting' AND cardinality(pg_blocking_pids(pid)) > 0)"
            );
            await cancellation.CancelAsync();
            await locked!.DisposeAsync();
            Assert.Equal(OutboxDispatchResult.FailureRecorded, await attempt);
        }
        finally
        {
            if (locked is not null)
                await locked.DisposeAsync();
        }

        var row = await ReadAsync(connection, message.MessageId);
        Assert.Equal(1, row.FailureCount);
        Assert.NotNull(row.DeadLetteredAt);
        Assert.Null(row.LeaseToken);
    }

    [Fact]
    public async Task OutboxFailure_WhenTheWorkerStopsWhileRecordingIt_IsStillRecorded()
    {
        string connection = await DatabaseAsync(postgres);
        var message = await EnqueueAsync(connection);
        await using var barrier = new NpgsqlConnection(connection);
        await barrier.OpenAsync(Token);
        NpgsqlTransaction? locked = null;
        int publications = 0;
        var publisher = new RecordingPublisher
        {
            OnPublish = async (_, token) =>
            {
                Interlocked.Increment(ref publications);
                locked = await barrier.BeginTransactionAsync(token);
                await using var command = new NpgsqlCommand(
                    "SELECT message_id FROM messages.pending FOR UPDATE",
                    barrier,
                    locked
                );
                await command.ExecuteScalarAsync(token);
                throw new IOException("publisher failed before shutdown");
            },
        };
        string named = new NpgsqlConnectionStringBuilder(connection)
        {
            ApplicationName = "shutdown-accounting",
        }.ConnectionString;
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<OutboxConsumer>(options => options.UseNpgsql(named));
        services.AddScoped(_ => publisher);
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
        var worker = Assert.IsAssignableFrom<BackgroundService>(
            Assert.Single(provider.GetServices<IHostedService>())
        );
        await worker.StartAsync(Token);
        try
        {
            await WaitAsync(
                connection,
                "SELECT EXISTS (SELECT 1 FROM pg_stat_activity WHERE datname = current_database() AND application_name = 'shutdown-accounting' AND cardinality(pg_blocking_pids(pid)) > 0)"
            );
            var stop = worker.StopAsync(Token);
            await locked!.DisposeAsync();
            await stop.WaitAsync(TimeSpan.FromSeconds(10), Token);
            Assert.False(worker.ExecuteTask!.IsFaulted);
        }
        finally
        {
            if (locked is not null)
                await locked.DisposeAsync();
            await worker.StopAsync(Token);
        }

        Assert.Equal(1, publications);
        var row = await ReadAsync(connection, message.MessageId);
        Assert.Equal(1, row.FailureCount);
        Assert.Null(row.LeaseToken);
    }
}
