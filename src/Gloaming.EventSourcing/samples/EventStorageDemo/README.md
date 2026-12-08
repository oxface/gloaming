# Native counter append example

One bounded counter uses Gloaming's aggregate/store APIs with native EF/PostgreSQL, ordinary
JSON and a consumer-owned clock/transaction. It has no dependency on Tenancy, Messaging,
ActorIdentity, the optional JSON codec or the Wholesale application.

```bash
export EVENT_STORAGE_DEMO_CONNECTION_STRING='<disposable PostgreSQL connection string>'
dotnet run --project src/Gloaming.EventSourcing/samples/EventStorageDemo/EventStorageDemo.csproj
```

[Program](Program.cs) explicitly migrates the consumer's `journal` schema.
[CounterAppendJourney](CounterAppendJourney.cs) starts one counter, appends two eligible
increases, reads committed history and rejects an increase above its ceiling. Its caller
owns native transaction/save/commit and supplies `TimeProvider.System`. Repeating the command
keeps the same stream and prints `journal append: version=3, value=22, rejected=4`.

[CounterCommands](CounterCommands.cs) makes decisions from the bounded observed history.
[CounterStore](CounterStore.cs) supplies the event envelope mapping and provided store;
[StorageDbContext](StorageDbContext.cs) selects custom stream/event records and table names.
Neither the counter ceiling nor its JSON aliases become library policy.

The provider suite's [storage tests](../../tests/EventSourcingPostgres.IntegrationTests/Storage) reuse this
mapping for encoding faults, JSON lifetime, provided-store version capture, alternate ownership
prefixes and default-envelope compatibility. Wholesale owns append concurrency, rollback,
bounded reads and history-dependent decisions. Current migrations remain unchanged.
See the [family contract](../../docs/capabilities.md) and native EF
package for append/rebuild responsibilities and limits; no hosting framework is required.
