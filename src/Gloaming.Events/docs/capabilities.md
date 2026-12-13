# Events composition and capabilities

This guide and the package-local contracts describe current capabilities, setup and supported limits.

## Supported composition

Serialization writes the exact registered runtime fact type and reads exact durable name/schema
pairs or explicit forward JSON upgrade paths. Registration collisions and incomplete/ambiguous
paths fail at construction; unknown identities and invalid payloads have typed
decoding errors. History validates a materialized, already ordered (afterVersion, throughVersion]
range for contiguous positions, exact bounds and nondecreasing recorded time. It neither selects
rows nor certifies excluded history.

Select only the packages needed by the consumer:

- [Gloaming.Events.Serialization](../Gloaming.Events.Serialization/README.md)
- [Gloaming.Events.History](../Gloaming.Events.History/README.md)

## Consumer obligations

Consumers define event families and schemas, native JSON options, explicit registrations, database
queries and pure domain reconstruction. Wholesale composes both utilities. The EventSourcing EF
adapter references History for its bounded reader; Serialization remains optional, including
for the independent direct-JSON counter. No shared domain-event base,
umbrella package, bus or handler registry is introduced.

Package selection, wiring and deferred features follow the
[rules shared by every family](../../../docs/design.md#dependencies-and-optional-execution).

## Deferred context

Generated discovery, AOT, other serializers and snapshot-plus-tail loading remain unsupported here.
These provider-free utilities supply no committed feed; the separately selected
[PostgreSQL feed module](../../Gloaming.EventSourcing/Gloaming.EventSourcing.EntityFrameworkCore.Postgres/README.md)
supplies one and states its scope and writer cost.
History itself has no loader; the optional EventSourcing EF adapter provides bounded native
prefix loading. Compatibility needs literal
historical payload tests; persisted progress and concurrency claims need real database proofs. The
EventSourcing capability catalog records related projection/stream directions.

Consumers own payload transformations. The optional codec validates/selects paths and
supports PassThrough for compatible optional-field additions.
[Package-local capabilities](../Gloaming.Events.Serialization/docs/capabilities.md) define routing,
ownership and rollout limits. Decoding compatibility performs no stored-event migration or
projection maintenance.

[Related event-store capability catalog](../../Gloaming.EventSourcing/docs/capabilities.md) records the persisted-stream and projection directions.
