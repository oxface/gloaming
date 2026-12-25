# Counter storage mapping

A test-owned EventSourcing mapping that the behaviour suite's
[storage tests](../../Behaviour/EventStore/Storage) run on PostgreSQL, SQL Server and SQLite. One counter
stream uses Gloaming's native EF storage with ordinary JSON payloads. It has no dependency on
Tenancy, Messaging, ActorIdentity, the optional JSON codec, the Wholesale application or any EF
database provider, and no executable or migrations: the tests create its tables with
`EnsureCreatedAsync`.

[StorageDbContext](StorageDbContext.cs) selects custom stream and event records and table names.
Its options select the database, and the caller supplies the payload column mapping, which is
the consumer's per database: jsonb on PostgreSQL, text through a value converter elsewhere.
[CounterReader](CounterReader.cs) reads a counter's committed value through the shared
[history reader](CounterHistoryReader.cs). The tests append with their own stores, so the
mapping holds no command path or business policy.

The storage tests use it for encoding faults, JSON lifetime, provided-store version capture,
expected versions, alternate ownership prefixes and default-envelope compatibility. Append
concurrency, rollback and bounded history reads are proven by the behaviour suite's other
classes on their own [ledger fixture](../../Behaviour/EventStore/RebuildConsumer.cs); Wholesale owns
history-dependent decisions and checked-in migrations.
See the [native EF package](../../../Gloaming.EventSourcing.EntityFrameworkCore/README.md) for
append/rebuild responsibilities and limits.
