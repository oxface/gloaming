using Gloaming.EventSourcing.EventStoreBehaviour;
using Gloaming.EventSourcing.EventStoreBehaviour.Storage;
using Gloaming.EventSourcing.FeedBehaviour;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.EventSourcing.Sqlite.Tests;

// SQLite admits one writer, so the classes whose proofs need a second one beside the first are not
// derived here: CompetingWriterBehaviour, DeadlockBehaviour, VersionedReadRepairBehaviour,
// RegenerationContentionBehaviour and RebuildCancellationBehaviour. SqliteSingleWriterTests proves
// what happens instead.
public sealed class SqliteAppendTests(SqliteFixture sqlite)
    : AppendBehaviour(new SqliteDatabase(sqlite));

public sealed class SqliteStoreTests(SqliteFixture sqlite)
    : StoreBehaviour(new SqliteDatabase(sqlite));

public sealed class SqliteMixedSaveTests(SqliteFixture sqlite)
    : MixedSaveBehaviour(new SqliteDatabase(sqlite));

public sealed class SqliteMixedSaveUniqueViolationTests(SqliteFixture sqlite)
    : MixedSaveUniqueViolationBehaviour(new SqliteDatabase(sqlite));

public sealed class SqliteEventHistoryReaderTests(SqliteFixture sqlite)
    : EventHistoryReaderBehaviour(new SqliteDatabase(sqlite));

public sealed class SqliteStateRowCopyTests(SqliteFixture sqlite)
    : StateRowCopyBehaviour(new SqliteDatabase(sqlite));

public sealed class SqliteChangeDetectionTests(SqliteFixture sqlite)
    : ChangeDetectionBehaviour(new SqliteDatabase(sqlite));

public sealed class SqliteRebuildSaveTests(SqliteFixture sqlite)
    : RebuildSaveBehaviour(new SqliteDatabase(sqlite));

public sealed class SqliteRebuildTests(SqliteFixture sqlite)
    : RebuildBehaviour(new SqliteDatabase(sqlite));

public sealed class SqliteRegenerationTests(SqliteFixture sqlite)
    : RegenerationBehaviour(new SqliteDatabase(sqlite));

public sealed class SqliteRegenerationRetryTests(SqliteFixture sqlite)
    : RegenerationRetryBehaviour(new SqliteDatabase(sqlite));

public sealed class SqliteHistoryReadRetryTests(SqliteFixture sqlite)
    : HistoryReadRetryBehaviour(new SqliteDatabase(sqlite));

public sealed class SqliteRegenerationConnectionTests(SqliteFixture sqlite)
    : RegenerationConnectionBehaviour(new SqliteDatabase(sqlite));

public sealed class SqliteRegenerationCancellationTests(SqliteFixture sqlite)
    : RegenerationCancellationBehaviour(new SqliteDatabase(sqlite));

// The committed feed's shared behaviour on SQLite. SQLite-only behaviour (one position per row,
// the single writer, the version-order capture check) is in SqliteFeedTests.
public sealed class SqliteFeedReadTests(SqliteFixture sqlite)
    : FeedReadBehaviour(new SqliteFeedHarness(sqlite));

public sealed class SqliteFeedProjectionTests(SqliteFixture sqlite)
    : FeedProjectionBehaviour(new SqliteFeedHarness(sqlite));

public sealed class SqliteFeedRetryTests(SqliteFixture sqlite)
    : FeedRetryBehaviour(new SqliteFeedHarness(sqlite));

public sealed class SqliteFeedSourceTests(SqliteFixture sqlite)
    : FeedSourceBehaviour(new SqliteFeedHarness(sqlite));

public sealed class SqliteFeedTimeoutTests(SqliteFixture sqlite)
    : FeedTimeoutBehaviour(new SqliteFeedHarness(sqlite));

public sealed class SqliteFeedCheckpointTests(SqliteFixture sqlite)
    : FeedCheckpointBehaviour(new SqliteFeedHarness(sqlite));

// A turn takes the lock, starts and reads the checkpoint, reads the page and advances the checkpoint.
// An activation takes the lock, reads the checkpoint, the head, the active generation and whether
// entries follow, and writes the generation.
public sealed class SqliteFeedStatementTests(SqliteFixture sqlite)
    : FeedStatementBehaviour(
        new SqliteFeedHarness(sqlite),
        new Dictionary<string, int>
        {
            ["read"] = 1,
            ["project"] = 5,
            ["activate"] = 6,
        }
    )
{
    protected override async Task<FailingSession> OpenFailingAsync(string connection) =>
        await FailingSqliteSession.OpenAsync(connection, Token);
}
