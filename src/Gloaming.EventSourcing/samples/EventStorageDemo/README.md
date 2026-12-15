# Native counter storage mapping

One bounded counter uses Gloaming's aggregate/store APIs with native EF/PostgreSQL, ordinary
JSON and a consumer-owned clock/transaction. It has no dependency on Tenancy, Messaging,
ActorIdentity, the optional JSON codec or the Wholesale application. It is a library that the
provider tests run; it has no executable or migrations of its own.

[CounterCommands](CounterCommands.cs) makes decisions from the bounded observed history.
[CounterStore](CounterStore.cs) supplies the event envelope mapping and provided store;
[StorageDbContext](StorageDbContext.cs) selects custom stream/event records and table names.
Neither the counter ceiling nor its JSON aliases become library policy.

The provider suite's [storage tests](../../tests/EventSourcingPostgres.Tests/Storage) use this
mapping for encoding faults, JSON lifetime, provided-store version capture, alternate ownership
prefixes and default-envelope compatibility. Wholesale owns append concurrency, rollback,
bounded reads, history-dependent decisions and checked-in migrations.
See the [family contract](../../docs/capabilities.md) and native EF
package for append/rebuild responsibilities and limits; no hosting framework is required.
