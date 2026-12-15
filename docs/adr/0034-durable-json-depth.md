# 0034: JSON depth at durable boundaries

Date: 2026-11-28. Status: Implemented.

Messaging envelopes and contribution values admit at most 64 nested JSON containers before
staging. A producer's larger parser/serializer setting must not admit a value that the
retained inbox/outbox or native provider cannot reconstruct. Invalid depth fails with
`JsonException`; transport byte quotas and business payload interpretation remain consumer-owned.

Technical contribution envelopes allow two additional wrapper containers. Workflow ledgers
allow three and map their existing JSON column through JSON text, so a provider's default
`JsonElement` codec does not impose a lower limit. Both derive their depth from
`JsonAdmission.MaximumDepth` ([0048](0048-envelope-payload-admission.md)). This preserves the
stored JSON shape, column type and existing numeric/protocol identities; it supplies no payload
migration.

The committed feed captures native source rows and already limits returned envelope bytes.
Its parser and JSON-text output comparison allow 65 nested containers, accommodating a
64-level payload plus whole-row wrapping while keeping depth independent of the byte budget.
The Delivery sample's Kafka adapters carry the payload as the record value with no wrapper.
Consumer projection and payload readers retain their own limits.

Provider regressions cover contribution completion, workflow duplicate recovery and deep
native feed rows. These repairs establish no new public reusable mechanism; the payload depth
itself is public under [0048](0048-envelope-payload-admission.md). See the
[message contract](../../src/Gloaming.Messaging/Gloaming.Messaging/README.md),
[workflow contract](../../src/Gloaming.Messaging/docs/workflows.md) and
[feed contract](../../src/Gloaming.EventSourcing/Gloaming.EventSourcing.EntityFrameworkCore.Postgres/README.md).
