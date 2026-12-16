using System.Data.Common;
using System.Text.Json;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Engines;
using DotNet.Testcontainers.Configurations;
using Gloaming.Messaging;
using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Messaging.Hosting;
using Gloaming.Messaging.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Testcontainers.PostgreSql;
using IsolationLevel = System.Data.IsolationLevel;

namespace Gloaming.Messaging.Postgres.PerformanceTests;

[SimpleJob(RunStrategy.Monitoring, launchCount: 1, warmupCount: 1, iterationCount: 5)]
[JsonExporterAttribute.Full]
public class PostgresDeliveryBenchmarks
{
    private const string Route = "delivery-benchmark";
    private const int BatchSize = 512;
    private static readonly StorageTable Outbox = new("delivery", "outbox");
    private static readonly StorageTable Inbox = new("delivery", "inbox");
    private PostgreSqlContainer? _postgres;
    private NpgsqlDataSource? _source;
    private ServiceProvider? _services;
    private Guid[] _submitted = [];

    [Params(1, 4)]
    public int Workers { get; set; }

    [Params(32, 1024)]
    public int RetainedMessages { get; set; }

    [GlobalSetup]
    public void StartDatabase() => StartAsync().GetAwaiter().GetResult();

    [GlobalCleanup]
    public void StopDatabase() => StopAsync().GetAwaiter().GetResult();

    [IterationSetup]
    public void PrepareBacklog() => PrepareAsync().GetAwaiter().GetResult();

    [IterationCleanup]
    public void VerifyBacklog() => VerifyAsync().GetAwaiter().GetResult();

    [Benchmark]
    public async Task DrainBacklog()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        await DrainAsync(deadline.Token);
    }

    private async Task StartAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var cancellation = deadline.Token;
        // Testcontainers tunes PostgreSQL for fast tests. Use server defaults for the baseline.
        _postgres = new PostgreSqlBuilder(
            "postgres:18.6@sha256:e3d24f6906d0760bf4da0dae872415391ededefad23fd471c47dc53b0ddf3c42"
        )
            .WithCommand(new OverwriteEnumerable<string>(["postgres"]))
            .Build();
        try
        {
            await _postgres.StartAsync(cancellation);
            _source = NpgsqlDataSource.Create(_postgres.GetConnectionString());
            await using var settings = _source.CreateCommand(
                "SELECT current_setting('server_version'), current_setting('fsync'), current_setting('synchronous_commit')"
            );
            await using var row = await settings.ExecuteReaderAsync(cancellation);
            if (
                !await row.ReadAsync(cancellation)
                || row.GetString(1) != "on"
                || row.GetString(2) != "on"
            )
                throw new InvalidOperationException(
                    "The benchmark requires PostgreSQL durability."
                );

            Console.WriteLine($"PostgreSQL {row.GetString(0)}, fsync=on, synchronous_commit=on");
            var registrations = new ServiceCollection();
            registrations.AddDbContext<DeliveryDatabase>(options => options.UseNpgsql(_source));
            registrations.AddPostgresOutbox<DeliveryDatabase>(Outbox);
            registrations.AddPostgresOutboxDispatcher<DeliveryDatabase, LocalPublisher>(
                Outbox,
                new(TimeSpan.FromSeconds(30), TimeSpan.Zero)
            );
            registrations.AddPostgresInbox<DeliveryDatabase>(Inbox);
            registrations.AddPostgresInboxProcessor<DeliveryDatabase>(
                Inbox,
                new(TimeSpan.FromSeconds(10))
            );
            registrations.AddInboxHandler<DeliveryDatabase, EffectHandler>(Route);
            _services = registrations.BuildServiceProvider(validateScopes: true);
            await using var scope = _services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<DeliveryDatabase>();
            await db.Database.EnsureCreatedAsync(cancellation);
            // The EF model holds only the handled effects; the storage DDL creates the
            // outbox and inbox.
            string connection = _postgres.GetConnectionString();
            await MessagingTables.CreateOutboxAsync(connection, Outbox, cancellation);
            await MessagingTables.CreateInboxAsync(connection, Inbox, cancellation);
        }
        catch
        {
            await StopAsync();
            throw;
        }
    }

    private async Task StopAsync()
    {
        await using var postgres = _postgres;
        await using var source = _source;
        await using var services = _services;
        _services = null;
        _source = null;
        _postgres = null;
    }

    private async Task PrepareAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var cancellation = deadline.Token;
        await using var reset = _source!.CreateCommand(
            "TRUNCATE delivery.inbox, delivery.outbox, delivery.handled"
        );
        await reset.ExecuteNonQueryAsync(cancellation);
        await EnqueueAsync(RetainedMessages, cancellation);
        await DrainAsync(cancellation);
        _submitted = await EnqueueAsync(BatchSize, cancellation);
    }

    private async Task<Guid[]> EnqueueAsync(int count, CancellationToken cancellation)
    {
        await using var scope = _services!.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<DeliveryDatabase>();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellation);
        var outbox = scope.ServiceProvider.GetRequiredService<IOutbox<DeliveryDatabase>>();
        var submitted = new Guid[count];
        for (int index = 0; index < submitted.Length; index++)
        {
            Guid id = Guid.NewGuid();
            submitted[index] = id;
            await outbox.EnqueueAsync(
                transaction.GetDbTransaction(),
                OutgoingMessage.FromPayload(id, Route, Route, 1, index, JsonSerializerOptions.Web),
                cancellation
            );
        }

        await transaction.CommitAsync(cancellation);
        return submitted;
    }

    private Task DrainAsync(CancellationToken cancellation) =>
        Task.WhenAll(Enumerable.Range(0, Workers).Select(_ => RunWorkerAsync(cancellation)));

    private async Task RunWorkerAsync(CancellationToken cancellation)
    {
        var services = _services!;
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            await using var dispatchScope = services.CreateAsyncScope();
            var dispatcher = dispatchScope.ServiceProvider.GetRequiredService<
                IOutboxDispatcher<DeliveryDatabase>
            >();
            var dispatched = await dispatcher.DispatchNextAsync(
                await dispatchScope
                    .ServiceProvider.GetRequiredService<DeliveryDatabase>()
                    .OpenDispatchConnectionAsync(cancellation),
                cancellation
            );
            await using var processScope = services.CreateAsyncScope();
            var processor = processScope.ServiceProvider.GetRequiredService<
                IInboxProcessor<DeliveryDatabase>
            >();
            var handler = processScope.ServiceProvider.GetRequiredKeyedService<
                IInboxHandler<DeliveryDatabase>
            >(Route);
            var processed = await EfMessaging.ProcessInTransactionAsync<DeliveryDatabase>(
                processScope.ServiceProvider,
                transaction =>
                    processor.ProcessNextAsync(transaction, Route, handler, cancellation),
                cancellation
            );
            if (
                dispatched == OutboxDispatchResult.NoWork
                && processed == InboxProcessingResult.NoWork
            )
                return;

            if (
                dispatched is not (OutboxDispatchResult.NoWork or OutboxDispatchResult.Published)
                || processed
                    is not (InboxProcessingResult.NoWork or InboxProcessingResult.Processed)
            )
                throw new InvalidOperationException(
                    $"Unexpected delivery results: {dispatched}, {processed}."
                );
        }
    }

    private async Task VerifyAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var cancellation = deadline.Token;
        await using var scope = _services!.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<DeliveryDatabase>();
        OutboxBacklogSnapshot backlog;
        await using (
            var transaction = await db.Database.BeginTransactionAsync(
                IsolationLevel.ReadCommitted,
                cancellation
            )
        )
        {
            backlog = await PostgresOutboxDiagnostics.ReadBacklogAsync(
                transaction.GetDbTransaction(),
                Outbox,
                Route,
                cancellation
            );
            await transaction.CommitAsync(cancellation);
        }

        var completed = await (
            from sent in db.Set<OutboxRow>()
            join received in db.Set<InboxRow>() on sent.MessageId equals received.MessageId
            join effect in db.Set<HandledItem>() on sent.MessageId equals effect.Id
            where
                _submitted.Contains(sent.MessageId)
                && sent.DispatchedAt != null
                && received.ProcessedAt != null
            select effect
        ).ToDictionaryAsync(effect => effect.Id, effect => effect.Value, cancellation);
        if (
            backlog.Pending != 0
            || backlog.DeadLetters != 0
            || completed.Count != BatchSize
            || await db.Set<HandledItem>().CountAsync(cancellation) != RetainedMessages + BatchSize
        )
            throw new InvalidOperationException(
                "The benchmark did not commit the expected delivery effects."
            );

        for (int index = 0; index < _submitted.Length; index++)
        {
            if (!completed.TryGetValue(_submitted[index], out int value) || value != index)
                throw new InvalidOperationException(
                    $"Missing or incorrect effect for message {index}."
                );
        }
    }

    private sealed class DeliveryDatabase(DbContextOptions<DeliveryDatabase> options)
        : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.MapInboxRows(Inbox.Schema, Inbox.Name);
            modelBuilder.MapOutboxRows(Outbox.Schema, Outbox.Name);
            modelBuilder
                .Entity<HandledItem>()
                .ToTable("handled", "delivery")
                .HasKey(item => item.Id);
        }
    }

    private sealed class HandledItem
    {
        public Guid Id { get; set; }
        public int Value { get; set; }
    }

    private sealed class LocalPublisher(IServiceScopeFactory factory) : IMessagePublisher
    {
        public async Task PublishAsync(OutgoingMessage message, CancellationToken cancellationToken)
        {
            await using var scope = factory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<DeliveryDatabase>();
            await using var transaction = await db.Database.BeginTransactionAsync(
                cancellationToken
            );
            var inbox = scope.ServiceProvider.GetRequiredService<IInbox<DeliveryDatabase>>();
            var incoming = new IncomingMessage(
                message.MessageId,
                Route,
                message.MessageName,
                message.SchemaVersion,
                message.Payload
            );
            if (
                await inbox.ReceiveAsync(
                    transaction.GetDbTransaction(),
                    Route,
                    incoming,
                    cancellationToken
                ) != InboxReceiveResult.Queued
            )
                throw new InvalidOperationException(
                    "The benchmark expected to enqueue a new message."
                );

            await transaction.CommitAsync(cancellationToken);
        }
    }

    private sealed class EffectHandler(DeliveryDatabase database)
        : EfInboxHandler<DeliveryDatabase>(database)
    {
        protected override Task HandleAsync(
            IncomingMessage message,
            DbTransaction transaction,
            CancellationToken cancellationToken
        )
        {
            cancellationToken.ThrowIfCancellationRequested();
            Database.Add(
                new HandledItem { Id = message.MessageId, Value = message.Payload.GetInt32() }
            );
            return Task.CompletedTask;
        }
    }
}
