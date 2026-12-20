# Native feed consumers

`FeedConsumer` owns ordinary ledger and tenant-qualified review journals plus generation-qualified
output tables. Its ledger reducer sums signed amounts; its review reducer counts named facts with
complete case-sensitive ownership keys. Both read only the canonically rendered event fields, its
source, stream key and envelope, through the public feed packages, so the same reducers run on
PostgreSQL and SQLite. Migrations and business readers
remain consumer-owned. This is a disposable library proof.

Native writers without Gloaming are plain ADO.NET sessions inside the tests: their unchanged
INSERT statement runs before and after feed installation. On PostgreSQL the native migration waits
for its in-flight transaction; subsequent inserts are captured without application feed
registration. Terminating or cancelling those sessions proves head/capture rollback, committed
recovery and cancellation of a genuinely blocked writer.

`EventFeed.Proof` pauses its PostgreSQL projection turn before or after its save, inside the turn
the EF runner owns; killing that child and running a fresh turn verifies output and checkpoint
recovery together. This host requires an explicitly supplied disposable `FEED_CONNECTION` and
executes no startup DDL.

The [shared feed suite](../../FeedBehaviour/EventSourcing.FeedBehaviour.csproj) runs these
consumers on both databases; the PostgreSQL
[FeedTests](../../EventSourcingPostgres.Tests/FeedTests.cs) and
[FeedRecoveryTests](../../EventSourcingPostgres.Tests/FeedRecoveryTests.cs), the
[SQLite feed tests](../../EventSourcingSqlite.Tests/SqliteFeedTests.cs) and the Library suite's
[FeedProcessDeathTests](../../EventSourcingPostgres.IntegrationTests/FeedProcessDeathTests.cs)
cover each database's own behaviour. The
[contract](../../../Gloaming.EventSourcing/README.md#committed-event-feed-contract) owns limits.
