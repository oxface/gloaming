# Native feed consumers

`FeedConsumer` owns ordinary ledger and tenant-qualified review journals plus generation-qualified
output tables. Its ledger reducer sums signed amounts; its review reducer counts named facts with
complete case-sensitive ownership keys. Both call only the public feed package. Migrations and
business readers remain consumer-owned. This is a disposable library proof.

Native writers without Gloaming are plain Npgsql sessions inside the tests: their unchanged
INSERT statement runs before and after feed installation. The native migration waits for its
in-flight transaction; subsequent inserts are captured without application feed registration.
Terminating or cancelling those sessions proves head/capture rollback, committed recovery and
cancellation of a genuinely blocked writer.

`EventFeed.Proof` pauses its public projection operation before or after its save, inside the turn it owns;
killing that child and running a fresh turn verifies output and checkpoint recovery together.
This host requires an explicitly supplied disposable `FEED_CONNECTION` and executes no startup DDL.

The in-process owning tests are [FeedTests](../../EventSourcingPostgres.Tests/FeedTests.cs) and
[FeedRecoveryTests](../../EventSourcingPostgres.Tests/FeedRecoveryTests.cs); the Library suite's
[FeedProcessDeathTests](../../EventSourcingPostgres.IntegrationTests/FeedProcessDeathTests.cs)
kill the child. The
[public contract](../../../Gloaming.EventSourcing.EntityFrameworkCore.Postgres/README.md) owns limits.
