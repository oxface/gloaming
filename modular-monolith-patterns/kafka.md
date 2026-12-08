# Native Kafka delivery with PostgreSQL inbox/outbox

Compose Kafka through the existing `IMessagePublisher` and typed PostgreSQL inbox/outbox
interfaces. The application owns the native Confluent client, routing, wire contract,
trusted producer mapping, consumer group, bootstrap position and poison-record policy.
This recipe adds no Gloaming package, runtime or reusable library mechanism.

> **Untested example.** The snippets below target Confluent.Kafka 2.x and the Gloaming
> PostgreSQL inbox/outbox interfaces, but the Gloaming repository does not compile or run
> them. Treat them as a starting point: the application owns their tests, its broker topology
> and the recovery behavior it selects.

The record format, table names and sample values are illustrative application choices.

## Publish retained intent

Enqueue `OutgoingMessage` in the producer module's ordinary native transaction. Save business
state and outbox work, then commit. Dispatch runs independently and claims work before invoking
the publisher; no producer database transaction spans Kafka I/O. See the
[PostgreSQL messaging contract](https://github.com/oxface/gloaming/blob/main/src/Gloaming.Messaging/Gloaming.Messaging.EntityFrameworkCore.Postgres/README.md).

The host owns a native `IProducer<byte[], byte[]>` configured with `Acks.All` and
`EnableIdempotence = true`, and reuses it for its selected lifetime. Keep credentials/TLS,
native timeouts and disposal in host composition. The publisher validates the selected route,
serializes the retained envelope and awaits `ProduceAsync`. It returns normally only when the
report says `PersistenceStatus.Persisted`; failed or unconfirmed acceptance throws.
Cancellation does not prove broker rejection.

```csharp
using System.Text;
using System.Text.Json;
using Confluent.Kafka;
using Gloaming.Messaging;

// An application-owned wire contract. TenantKey and other fields grant no authority.
sealed record WireEnvelope(
    Guid MessageId,
    string MessageName,
    int SchemaVersion,
    JsonElement Payload,
    string? TenantKey,
    string? CorrelationId,
    string? CausationId,
    string? TraceParent,
    string? TraceState
);

static class KafkaWire
{
    // One wire object around the core envelope's supported 64-level payload.
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        MaxDepth = 65,
    };

    internal static byte[] Encode(OutgoingMessage message) =>
        JsonSerializer.SerializeToUtf8Bytes(
            new WireEnvelope(
                message.MessageId,
                message.MessageName,
                message.SchemaVersion,
                message.Payload,
                message.TenantKey,
                message.CorrelationId,
                message.CausationId,
                message.TraceParent,
                message.TraceState
            ),
            Json
        );
}

sealed class KafkaPublisher(IProducer<byte[], byte[]> producer, string topic) : IMessagePublisher
{
    public async Task PublishAsync(OutgoingMessage message, CancellationToken token)
    {
        if (message.RouteKey != topic)
            throw new InvalidDataException("unknown-route");

        var result = await producer.ProduceAsync(
            topic,
            new Message<byte[], byte[]>
            {
                // An item key for partitioning; neither delivery identity nor a credential.
                Key = Encoding.UTF8.GetBytes(
                    message.Payload.GetProperty("item").GetGuid().ToString()
                ),
                Value = KafkaWire.Encode(message),
            },
            token
        );
        if (result.Status != PersistenceStatus.Persisted)
            throw new InvalidOperationException("Broker acceptance is unconfirmed.");
    }
}
```

The example's wire codec allows one wrapper around the core's 64-level JSON payload (65 total).
Keep application payload admission and transport byte/depth budgets consistent before durable
staging; another transport contract may impose stricter consumer-owned limits.

Keep MessageId unchanged across dispatch attempts. A producer session's idempotence does not
deduplicate a fresh producer after process loss. Broker acceptance can precede recorded outbox
completion; receiving intake must still deduplicate. Kafka partition order does not establish
domain causality or FIFO from an independently scheduled outbox.

## Commit intake before advancing a position

Select a native consumer group and bootstrap/reset policy explicitly; the reset below is an
example, not a production retention/replay decision. Disable **both** `EnableAutoCommit` and
`EnableAutoOffsetStore`. Native prefetch may continue internally, but the application accepts
one delivered record at a time. See the native client's
[offset-management guidance](https://docs.confluent.io/kafka-clients/dotnet/current/overview.html).

For each record:

1. Decode the selected wire contract and map its trusted native route to the application's
   stable producer namespace. MessageId, message alias/version and business metadata come from
   the validated envelope. An asserted producer name or TenantKey alone grants no authority.
2. Create a fresh scope and receiving DbContext. Begin an explicit native ReadCommitted
   transaction, call `IInbox<TContext>.ReceiveAsync`, then commit.
3. After committed intake, call `consumer.Commit(record)`. Both `Queued` and `AlreadyReceived`
   permit this acknowledgement. An unobserved/failed database commit does not.
4. Dispose the operation scope before accepting more work. Local business processing runs
   separately through `IInboxProcessor<TContext>` with its own fresh scopes and atomic local
   effects/completion. Do not hold Kafka intake across slow external work.

```csharp
using System.Text.Json;
using Confluent.Kafka;
using Gloaming.Messaging;
using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Messaging.EntityFrameworkCore.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

static class KafkaIntake
{
    internal const string Subscription = "kafka-example.effects.v1";
    internal const string Producer = "example-exporter-v1"; // Assigned from the admitted route.

    internal static IConsumer<byte[], byte[]> CreateConsumer(string broker, string group) =>
        new ConsumerBuilder<byte[], byte[]>(
            new ConsumerConfig
            {
                BootstrapServers = broker,
                GroupId = group,
                EnableAutoCommit = false,
                EnableAutoOffsetStore = false,
                AutoOffsetReset = AutoOffsetReset.Earliest, // An explicit example choice.
            }
        ).Build();

    // Accepts one record at a time. Any exception stops the loop before a later commit.
    internal static async Task RunAsync(
        IConsumer<byte[], byte[]> consumer,
        IServiceScopeFactory scopes,
        CancellationToken token
    )
    {
        while (!token.IsCancellationRequested)
        {
            var record = consumer.Consume(token);
            await ReceiveAsync(record, scopes, token);
            consumer.Commit(record); // Only after the receiving transaction committed.
        }
    }

    static async Task<InboxReceiveResult> ReceiveAsync(
        ConsumeResult<byte[], byte[]> record,
        IServiceScopeFactory scopes,
        CancellationToken token
    )
    {
        var incoming = Decode(record);
        await using var scope = scopes.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<ReceiverDatabase>();
        await using var transaction = await database.Database.BeginTransactionAsync(
            System.Data.IsolationLevel.ReadCommitted,
            token
        );
        var result = await scope
            .ServiceProvider.GetRequiredService<IInbox<ReceiverDatabase>>()
            .ReceiveAsync(Subscription, incoming, token);
        await transaction.CommitAsync(token);
        return result;
    }

    static IncomingMessage Decode(ConsumeResult<byte[], byte[]> record)
    {
        var wire = record.Message.Value is { } value
            ? JsonSerializer.Deserialize<WireEnvelope>(value, KafkaWire.Json)
            : null;
        if (wire is null || wire.MessageId == Guid.Empty || wire.MessageName != "example.changed")
            throw new InvalidDataException("invalid-envelope");

        return new IncomingMessage(
            wire.MessageId,
            Producer,
            wire.MessageName,
            wire.SchemaVersion,
            wire.Payload,
            wire.TenantKey,
            wire.CorrelationId,
            wire.CausationId,
            wire.TraceParent,
            wire.TraceState
        );
    }
}

sealed class ReceiverDatabase(DbContextOptions<ReceiverDatabase> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder model) =>
        model.ConfigurePostgresInbox("receiver", "inbox");

    // Guard the synchronous SaveChanges overload the same way.
    public override Task<int> SaveChangesAsync(
        bool acceptAllChangesOnSuccess,
        CancellationToken token = default
    )
    {
        this.ValidateInboxChanges();
        return base.SaveChangesAsync(acceptAllChangesOnSuccess, token);
    }
}
```

Register the receiving side with the PostgreSQL inbox services, an inbox processor and the
application's handlers:

```csharp
services.AddDbContext<ReceiverDatabase>(options => options.UseNpgsql(connectionString));
services.AddPostgresInbox<ReceiverDatabase>();
services.AddPostgresInboxProcessor<ReceiverDatabase>(new(TimeSpan.FromSeconds(1)));
services.AddInboxHandler<ReceiverDatabase, EffectHandler>(KafkaIntake.Subscription);
```

The sending module's DbContext maps its outbox with `ConfigurePostgresOutbox` and calls
`ValidateOutboxChanges` from both save overloads in the same way. Production schema
placement, migrations, grants, tenant admission and reader permissions stay with the
application.

If intake fails, stop that consumer attempt or deliberately seek/retry the same record before
reading further. Do not catch a failure, continue and later commit a higher position in that
partition. Kafka commits a next position; it does not acknowledge arbitrary independent records.
This recipe supplies no parallel-intake watermark, batch acknowledgement or partition scheduler.

Intake commit followed by offset-commit failure can redeliver. Reconcile through retained intake
in a fresh scope; do not repeat business work directly from the broker record. Ownership-loss
errors such as Local_State or UnknownMemberId do not roll back the committed receipt. They must
not become a blanket policy that ignores every Kafka exception. The host owns fail-stop/restart,
backoff and readiness.

## Reject or retain poison work deliberately

Malformed or conflicting records have not entered accepted intake. The library's
[inbox dead letters](https://github.com/oxface/gloaming/blob/main/src/Gloaming.Messaging/docs/inbox-recovery.md) instead describe failures
after accepted intake; they cannot dispose an undecodable Kafka record.

The loop above fails stop at a malformed or conflicting record and leaves later valid work
unacknowledged. An application may select a different explicit policy: commit a receiver-owned
quarantine record before committing that position. Distinguish controlled reasons such as
invalid envelopes and identity/content conflicts; database/storage failures still propagate.

A quarantine record should retain a source-incarnation key, topic, partition, position, raw
key/value bytes, ordered headers and broker timestamp. Repeating disposition should check
retained content rather than overwrite it. Use a new admitted source incarnation after relevant
cluster/topic recreation; topic name plus numeric offset is not permanent source identity.

This is example policy, not a Gloaming quarantine store. Applications choose operator
authority, disclosure, retention and repair/replay. Retained payloads/headers may contain sensitive
data. No replay UI, automatic discard, automatic evidence expiry or application admission follows
from this recipe.

## Lifetime and recovery

Bound native publication and operation budgets. Cancel a native `Consume` call cooperatively,
await it, then close/dispose its consumer; do not use that consumer concurrently from another
thread during close. Stop new work before shutdown. A pending database/offset boundary remains
uncertain under process loss; fresh operation scopes and retained delivery identity own recovery.
Producer delivery timers, native session limits and external process termination are separate
policies. No wrapper here bounds arbitrary user code or supplies a supervisor.

The host also owns source retention and receipt evidence lifetime. Deleting a processed receipt
ends its deduplication/content evidence; replay may execute old work again. A new group cannot
recover broker records removed by retention. Separate query projection rebuilds from historical
email, inference and other external effects. Kafka producer transactions do not atomically commit
PostgreSQL effects.

## Limits

Gloaming's PostgreSQL provider tests cover the inbox/outbox interfaces this recipe uses; nothing
in the repository exercises the Kafka composition. The recipe assumes one sequential intake loop
per consumer. Managed-service TLS/ACLs, cooperative/new consumer protocols, multiple partitions,
parallel intake, broker availability, throughput and production migrations require the
application's own evidence. No Share Groups dependency or new Gloaming root runtime is
introduced.
