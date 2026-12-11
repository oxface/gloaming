# 0030: Native Kafka adapters preserve existing delivery authority

Date: 2026-10-25. Status: Implemented. This is application guidance; the 2026-12-08
amendment removed its executable proof.

## Decision

Provide a native Kafka application recipe over the existing IMessagePublisher and
typed PostgreSQL inbox/outbox interfaces. Native producer/consumer ownership stays with the
application. No Kafka runtime, serialization standard, worker registry or new Gloaming package
is introduced. Routing, trusted origin, group/bootstrap position, quarantine and replay/retention
remain consumer policy.

Sequential intake commits its receiving transaction before committing the consumed record's
Kafka position. Unaccepted earlier records cannot be skipped by later acknowledgements. Committed
receipts reconcile duplicates after uncertain database/offset outcomes; local inbox processing
retains its independent atomic effects/completion protocol. Producer idempotence does not remove
the need for receiving deduplication after fresh-process publication.

## Consequences

This establishes **no new reusable mechanism**. The existing transport seam has native HTTP,
RabbitMQ and now Kafka example adapters. A wrapper over the Kafka client would leave the selected
application obligations exposed; no additional interface is justified by this recipe.

The [public guide](../../modular-monolith-patterns/kafka.md) owns the selected composition. It
does not select production HA, credentials/TLS, a managed vendor, arbitrary partition
concurrency, automatic poison policy or a shared replay engine. Parallel intake and another
reusable module require demonstrated coordination/depth and separate review.

## Amendment 2026-12-08: untested example

The recipe was originally backed by an independently packaged Kafka consumer, a Testcontainers
broker journey and a fault-injecting frame proxy with its own test project. That proof exercised
application code, not a Gloaming mechanism, and cost more to maintain and run than the
guarantees it protected. It is removed. The guide now inlines the essential publisher, intake
loop and inbox mapping as an **untested example**, and says so. The inbox/outbox interfaces it
composes keep their own PostgreSQL provider tests; the Kafka composition, its recovery behavior
and its topology are the adopting application's to verify.
