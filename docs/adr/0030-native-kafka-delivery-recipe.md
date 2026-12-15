# 0030: Native Kafka adapters preserve existing delivery authority

Date: 2026-10-25. Status: Implemented. The adapters and their real-broker proofs are in the
[Delivery sample](../../src/Gloaming.Messaging/samples/Delivery/README.md); the
[application recipe](../../modular-monolith-patterns/kafka.md) describes their composition.

## Decision

Applications compose Kafka, like RabbitMQ, through the existing `IMessagePublisher` and typed
PostgreSQL inbox/outbox interfaces. The Delivery sample carries a compiled adapter pair over
native Confluent.Kafka, next to its RabbitMQ adapters: a publisher that returns only when the
broker reports `PersistenceStatus.Persisted`, used with the `Acks.All` idempotent producer its
factory builds, and a sequential receiver that commits a record's position only after its
inbox intake committed. Native producer/consumer ownership stays with the application. No
Kafka runtime, serialization standard, worker registry or Gloaming package is introduced.
Routing, trusted origin, group/bootstrap position, quarantine and replay/retention remain
consumer policy.

Within one consumer attempt, the sample receiver stops at a failure, including an inadmissible
record, without processing later records, and the host closes that consumer before receiving
again. A failure before the position commit leaves the position where it was; an exception from
the position commit itself leaves its outcome uncertain, which is safe because intake has
already committed. Across restarts, a record that was not accepted is redelivered only from a
usable committed position or under a reset policy that replays retained records. With neither,
for example under Confluent's default `Latest` with no position or one out of range, the
restarted member starts after it and the record is skipped. The reset policy stays with the
host, and the proofs show both outcomes.
Committed receipts reconcile duplicates after uncertain database/offset outcomes; local inbox
processing retains its independent atomic effects/completion protocol. Producer idempotence
does not remove the need for receiving deduplication after fresh-process publication.

The Delivery suite proves the pair against `apache/kafka` and PostgreSQL containers: outbox
dispatch through Kafka into the inbox, publication that Kafka does not confirm as persisted, a
rollback and a crash between committed intake and the position commit, the fail-stop at an
inadmissible record, a restart without a committed position under `Earliest` and under the
default reset policy, and the admission rules. The recipe carries no code of its own; it links
to the compiled adapters.

## Consequences

This establishes **no new reusable mechanism**. The existing transport seam has native HTTP,
RabbitMQ and Kafka sample adapters. Whether a `Gloaming.Messaging.Kafka` package is worth
having is decided after the consumer's adoption shows what is reusable. Confluent's client owns
most of its own lifecycle, so the reusable part would be the adapters rather than a session
wrapper like the [RabbitMQ package](0021-optional-rabbitmq-session-lifecycle.md).

The sample's worker roles still run RabbitMQ; the Kafka adapters are exercised by the proofs,
not by a sample host. The proofs use one broker, one partition per topic, the classic group
protocol and local plaintext. They do not select production HA, credentials/TLS, a managed
vendor, arbitrary partition concurrency, automatic poison policy or a shared replay engine.
Parallel intake and another reusable module require demonstrated coordination/depth and
separate review.
