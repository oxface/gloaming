# ADR 0009: Module-owned transactional outbox and independent dispatch

Date: 2026-10-08. Status: Implemented.

Each adopting module owns its typed native DbContext, schema/table, business contracts and
transaction. Explicit enqueue inserts at once on that module's transaction, which the caller
passes; business changes, events/required aggregate state where applicable, and outgoing work
share the caller's commit. No universal Gloaming unit of work or mandatory context/event dependency is added.
Different modules receive/commit independently, preserving a future service boundary without
assuming a distributed or shared cross-module transaction.

The Messaging family has a provider-free envelope/publisher contract with storage-neutral
outbox/inbox role contracts, an EF adapter with worker bodies, optional workers in a Hosting
package, and an EF-free PostgreSQL storage package. PostgreSQL uses JSONB and its own clock and
lease semantics. The module deploys its tables and gives the stores their identities; the EF
adapter supplies no inbox or outbox mappings. The adapter is not a promise of supported dispatch
on another DBMS; no public SQL dialect or lease repository is introduced. Transport implementations,
routes, confirmations and receiving acknowledgements remain consumer source.

Callable dispatch begins its own short native ReadCommitted transactions on an open connection
the caller supplies. Commit a token/expiry claim
before publication, publish without a database transaction, and fence completion/retry with
the same unexpired token. External acceptance cannot be atomically committed with the completion
write. Delivery may repeat with stable identity; receiver idempotency remains necessary.
The optional sequential hosted worker invokes this same operation in fresh scopes and does
not apply migrations, activate producer publication or discover modules.

Durable intake is independently selected. Retain a complete envelope, commit intake,
acknowledge transport, then later commit local effects, completion and outgoing work together.
[ADR 0010](0010-durable-inbox-local-processing.md) records that protocol. MessageId identifies
delivery; correlation groups related work and causation identifies immediate cause.
Delivery deduplication and logical business-action identity have different lifetimes.

See the [library-local contract](../../src/Gloaming.Messaging/docs/capabilities.md) for independent enqueue, dispatch and intake composition.
