# Native Kafka delivery with PostgreSQL inbox/outbox

This recipe carries messages from the sender's outbox to the receiver's inbox over Kafka.
[Messaging](messaging.md#add-a-broker) says when to add a broker.

The [Kafka package](https://github.com/oxface/gloaming/blob/main/src/Gloaming.Messaging/Gloaming.Messaging.Kafka/README.md)
holds the mapping between an envelope and a record, with
[fixed header names](https://github.com/oxface/gloaming/blob/main/src/Gloaming.Messaging/Gloaming.Messaging.Kafka/README.md#on-the-wire).
The application owns the rest, with Confluent's client:

| The application owns | Section |
| --- | --- |
| The producer and consumer: settings, credentials, lifetime | [Publish](#publish-retained-intent), [Lifetime](#lifetime-and-recovery) |
| The topics, and the route from a message to its topic | [Publish](#publish-retained-intent) |
| The record key | [Choose the record key](#choose-the-record-key) |
| The consumer group, its reset policy and its position | [Commit intake](#commit-intake-before-advancing-a-position) |
| The producer that a topic is trusted to carry | [Commit intake](#commit-intake-before-advancing-a-position) |
| Records that intake cannot accept | [Reject or retain](#reject-or-retain-poison-work-deliberately) |

The adapter pair is compiled code in the
[Delivery sample](https://github.com/oxface/gloaming/blob/main/src/Gloaming.Messaging/samples/Delivery/README.md),
next to its RabbitMQ adapters:

- [`KafkaExportPublisher`](https://github.com/oxface/gloaming/blob/main/src/Gloaming.Messaging/samples/Delivery/Worker/Transport/KafkaExportPublisher.cs)
  publishes a retained outbox message and returns only when the broker reports it persisted.
- [`KafkaRenderReceiver`](https://github.com/oxface/gloaming/blob/main/src/Gloaming.Messaging/samples/Delivery/Worker/Transport/KafkaRenderReceiver.cs)
  admits a record, commits its inbox intake and only then commits the record's position.
- [`KafkaIntakeWorker`](https://github.com/oxface/gloaming/blob/main/src/Gloaming.Messaging/samples/Delivery/Worker/KafkaIntakeWorker.cs)
  hosts the receiver's loop on a thread of its own and stops the host when a record fails.

The [Kafka proofs](https://github.com/oxface/gloaming/blob/main/src/Gloaming.Messaging/tests/MessagingDelivery.IntegrationTests/Rendering/KafkaTests.cs)
run all three against a real broker and PostgreSQL in containers. Copy the three files into the
application, reference the Kafka package, and replace the sample's route, producer name and
render command with its own. The topic names, record key and sample values are illustrative choices.

## Publish retained intent

Enqueue `OutgoingMessage` in the producer module's ordinary native transaction. Save business
state and outbox work, then commit. Dispatch runs independently and claims work before invoking
the publisher; no producer database transaction spans Kafka I/O. See the
[PostgreSQL messaging contract](https://github.com/oxface/gloaming/blob/main/src/Gloaming.Messaging/Gloaming.Messaging.Postgres/README.md).

The host owns one native producer for its selected lifetime. `KafkaExportPublisher.CreateProducer`
builds it from the host's `ProducerConfig` and sets the two settings the publisher relies on:
`Acks.All` and `EnableIdempotence`. Bootstrap servers, credentials/TLS, native timeouts and
disposal stay in host composition. `PublishAsync` validates the route, maps the message with the
package and awaits `ProduceAsync` on the configured topic with a five-second bound. It returns
normally only when the delivery report says `PersistenceStatus.Persisted`. A failed or unconfirmed
report throws, so the outbox retries; a producer built without acknowledgements reports
`PossiblyPersisted` and never completes outbox work. Cancellation does not withdraw a record the
producer already queued.

The outbox accepts payloads up to its budget, 1 MiB unless set. On PostgreSQL it publishes the
payload without the whitespace JSONB renders, but with every number in positional form, so each
number written with an exponent is up to 320 characters longer than measured. With headers, that
can exceed Kafka's default record size limit of about 1 MB; such a record fails on every attempt
until the application raises the broker, topic and producer limits or lowers the outbox's
`maximumPayloadBytes` below the record limit, leaving room for headers and any exponent expansion.
Keep application payload admission and transport byte budgets consistent
before durable staging; another transport contract may impose stricter consumer-owned limits.

Keep MessageId unchanged across dispatch attempts. A producer session's idempotence does not
deduplicate a fresh producer after process loss. Broker acceptance can precede recorded outbox
completion; receiving intake must still deduplicate.

## Choose the record key

The envelope has no ordering key, so the publisher passes the
[record key](https://github.com/oxface/gloaming/blob/main/src/Gloaming.Messaging/Gloaming.Messaging.Kafka/README.md#record-key)
to the package. The sample passes the MessageId, which keeps a repeated publication in its
original's partition. An entity's ID keeps all records of that entity in one partition, but not in
order, because the outbox can publish a later change first. With either key, the receiver
[compares the entity's version](messaging.md#order-and-repeats). A compacted topic whose record key
is the entity's ID is
[not a source for a rebuild](replay.md#why-sending-the-old-messages-again-does-nothing). The key is
neither delivery identity nor a credential.

## Commit intake before advancing a position

`KafkaRenderReceiver.CreateConsumer` builds a subscribed consumer with **both**
`EnableAutoCommit` and `EnableAutoOffsetStore` disabled, so only committed intake advances the
group. The host selects the consumer group and must choose the reset policy:
`CreateConsumer` throws `ArgumentException` when `AutoOffsetReset` is unset. Native prefetch may
continue internally, but the receiver accepts one record at a time. See the native client's
[offset-management guidance](https://docs.confluent.io/kafka-clients/dotnet/current/overview.html).

A restarted member resumes at the group's committed position. Where there is none (a new
group, or a failure before the first position commit) or it is out of range (records removed
by retention), the reset policy decides: `Earliest` replays the records the partition still
holds, while `Latest`, Confluent's default, starts after them. Every redelivery guarantee below
therefore requires a committed position or a reset policy that replays the retained, unaccepted
work. The sample and its proofs choose `AutoOffsetReset.Earliest`. Choosing the policy, and how
far back to replay, is a production retention/replay decision that stays with the host.

For each record, `ReceiveAsync`:

1. Admits the record. `Parse` names the only producer that the topic is trusted to carry
   (`exports`), and the package
   [refuses](https://github.com/oxface/gloaming/blob/main/src/Gloaming.Messaging/Gloaming.Messaging.Kafka/README.md#what-is-refused)
   a record that names another producer or is not a valid envelope. `Parse` then validates the
   render command. An asserted producer name or TenantKey alone grants no authority.
2. Creates a fresh scope and receiving DbContext, begins a native transaction, calls
   `IInbox<TContext>.ReceiveAsync` and commits.
3. Commits the record's position with `consumer.Commit(record)`. Both `Queued` and
   `AlreadyReceived` permit this; an unobserved or failed database commit does not.

A failure before step 3 leaves the position where it was. A failure of `Commit(record)` itself
is uncertain: the broker may or may not have stored the new position. Either outcome is safe,
because the intake has committed: a restart either resumes after the record or redelivers it,
and the inbox reports the redelivery as already received.

`Run` repeats this on the calling thread until cancellation or the first failure. The consumer
has then fetched past the failed record, so close it (or seek back to that record) before
receiving again; a new consumer resumes from the committed position, or where the reset policy
says when there is none (see above). `Consume` blocks its thread while it waits, so the host
runs the loop on a thread of its own. The sample's
[`KafkaIntakeWorker`](https://github.com/oxface/gloaming/blob/main/src/Gloaming.Messaging/samples/Delivery/Worker/KafkaIntakeWorker.cs)
is that host part: a `BackgroundService` that runs `Run` on a long-running task, closes the
consumer when the loop ends, and lets a failure fault the worker, so that under
`BackgroundServiceExceptionBehavior.StopHost` the host stops. Copy it with the adapters. Local
business processing runs
separately through `IInboxProcessor<TContext>`, one step per fresh scope and transaction of its
caller, with atomic local effects and completion. Do not hold Kafka intake across slow external work.

The receiving module names its inbox table with a `StorageTable`, as the sample's
[`RenderDbContext`](https://github.com/oxface/gloaming/blob/main/src/Gloaming.Messaging/samples/Delivery/Rendering/RenderDbContext.cs)
does, and [creates the table in its migration](data-ownership.md#tables-and-migrations).
[`RenderServices`](https://github.com/oxface/gloaming/blob/main/src/Gloaming.Messaging/samples/Delivery/Rendering/RenderServices.cs)
registers the inbox, its processor and the handler. The sending module names its outbox table the
same way and enqueues with `EnqueueAsync` on the transaction it
began through the context. Neither context needs a save override. Production
schema placement, migrations, grants, tenant admission and reader permissions stay with the
application.

If intake fails, stop that consumer attempt or deliberately seek/retry the same record before
reading further. Do not catch a failure, continue and later commit a higher position in that
partition. Kafka commits a next position; it does not acknowledge arbitrary independent records.
The sample supplies no parallel-intake watermark, batch acknowledgement or partition scheduler.

A crash after committed intake but before the position commit redelivers the record, given a
committed position or a replaying reset policy; the inbox reports it as already received and
the receiver then commits the position. Without either, the restarted member skips the record,
which is still safe for that record because its intake committed. Reconcile through
retained intake in a fresh scope; do not repeat business work directly from the broker record.
Ownership-loss errors such as Local_State or UnknownMemberId do not roll back the committed
receipt. They must not become a blanket policy that ignores every Kafka exception. The host owns
fail-stop/restart, backoff and readiness.

## Reject or retain poison work deliberately

Malformed or conflicting records have not entered accepted intake. The library's
[inbox dead letters](https://github.com/oxface/gloaming/blob/main/src/Gloaming.Messaging/docs/inbox-recovery.md) instead describe failures
after accepted intake; they cannot dispose an undecodable Kafka record.

The sample fails stop: `Parse` throws `InvalidDataException` for an invalid envelope, or inbox
intake throws `JsonException` for a payload beyond the inbox's budget; either way `Run`
stops without committing that record's position, `KafkaIntakeWorker` faults and the host stops,
and later valid work in the partition stays unacknowledged until the deployment acts. That
holds only while a restart replays the record, which is why the host must choose a reset
policy: with no committed position and `Latest`, a restarted member starts after the record and
it is skipped without any decision. An application may select a
different explicit policy: commit a receiver-owned quarantine record before committing that
position. Distinguish controlled reasons such as invalid envelopes and identity/content
conflicts; database/storage failures still propagate. For an invalid envelope, `KafkaEnvelope.Read`
throws `MessageEnvelopeException`, whose `Reason` names the invalid part. The copied `Parse` wraps
it, so around `ReceiveAsync` catch `InvalidDataException` and look for it in `InnerException`.

A quarantine record should retain a source-incarnation key, topic, partition, position, raw
key/value bytes, ordered headers and broker timestamp. Repeating disposition should check
retained content rather than overwrite it. Use a new admitted source incarnation after relevant
cluster/topic recreation; topic name plus numeric offset is not permanent source identity.

Quarantine is application policy, not a Gloaming store, and the sample does not implement it.
Applications choose operator authority, disclosure, retention and repair/replay. Retained
payloads/headers may contain sensitive data. No replay UI, automatic discard, automatic evidence
expiry or application admission follows from this recipe.

## Lifetime and recovery

Bound native publication and operation budgets. Cancel a native `Consume` call cooperatively,
await it, then close/dispose its consumer; do not use that consumer concurrently from another
thread during close. Stop new work before shutdown. A pending database/offset boundary remains
uncertain under process loss; fresh operation scopes and retained delivery identity own recovery.
Producer delivery timers, native session limits and external process termination are separate
policies. No wrapper here bounds arbitrary user code or supplies a supervisor.

The host also owns source retention and receipt evidence lifetime. Deleting a processed receipt
ends its deduplication/content evidence; replay may execute old work again. A new group cannot
recover broker records removed by retention. To fill or rebuild a copy of another service's data,
follow [replay](replay.md), which also keeps rebuilds apart from email, inference and other external
effects. Kafka producer transactions do not atomically commit PostgreSQL effects.

## Limits

The proofs cover outbox dispatch through Kafka into the inbox through the hosted worker, with
every `Consume` on the worker's own thread, publication that Kafka does not
confirm as persisted, a rollback and a crash between committed intake and the position commit,
a fail-stop at an inadmissible record that faults the worker and stops its host, a restart
without a committed position under `Earliest`, the refusal of an unset reset policy, and the
refusal of an unsupported schema version. The Kafka package's own tests cover which records are
valid envelopes, without a broker. A failing position commit is
reasoned about above, not exercised. The proofs use one broker, one partition per topic, the classic
group protocol, local plaintext and sequential commits. A
crash is simulated by disposing a consumer without closing it, so it neither commits nor leaves
the group, as after process loss. The hosted worker runs in an in-process host; the sample's
`--role receive` still runs RabbitMQ, and selecting the transport is the application's
composition. Managed-service TLS/ACLs, the new consumer
protocol, multiple partitions and rebalances during intake, parallel intake, broker
availability, throughput and production migrations require the application's own evidence.
