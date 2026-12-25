using Gloaming.EventSourcing.FeedBehaviour;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.EventSourcing.Postgres.Tests;

// The committed feed's shared behaviour on PostgreSQL. PostgreSQL-only behaviour (transaction
// grouping, snapshot visibility, advisory turn locks, writer fencing) is in FeedTests and
// FeedRecoveryTests.
public sealed class PostgresFeedReadTests(PostgreSqlFixture postgres)
    : FeedReadTests(new PostgresFeedHarness(postgres));

public sealed class PostgresFeedProjectionTests(PostgreSqlFixture postgres)
    : FeedProjectionTests(new PostgresFeedHarness(postgres));

public sealed class PostgresFeedCheckpointTests(PostgreSqlFixture postgres)
    : FeedCheckpointTests(new PostgresFeedHarness(postgres));
