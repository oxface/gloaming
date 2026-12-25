using Gloaming.EventSourcing.FeedBehaviour;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.EventSourcing.Sqlite.Tests;

// The committed feed's shared behaviour on SQLite. SQLite-only behaviour (one position per row,
// the single writer, the version-order capture check) is in SqliteFeedTests.
public sealed class SqliteFeedReadTests(SqliteFixture sqlite)
    : FeedReadTests(new SqliteFeedHarness(sqlite));

public sealed class SqliteFeedProjectionTests(SqliteFixture sqlite)
    : FeedProjectionTests(new SqliteFeedHarness(sqlite));

public sealed class SqliteFeedCheckpointTests(SqliteFixture sqlite)
    : FeedCheckpointTests(new SqliteFeedHarness(sqlite));
