using Gloaming.EventSourcing.EventStoreBehaviour;
using Gloaming.EventSourcing.EventStoreBehaviour.Storage;
using Gloaming.EventSourcing.FeedBehaviour;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.EventSourcing.Postgres.Tests;

public sealed class PostgresEventHistoryReaderTests(PostgreSqlFixture postgres)
    : EventHistoryReaderBehaviour(new PostgreSqlDatabase(postgres));

public sealed class PostgresStateRowCopyTests(PostgreSqlFixture postgres)
    : StateRowCopyBehaviour(new PostgreSqlDatabase(postgres));

public sealed class PostgresChangeDetectionTests(PostgreSqlFixture postgres)
    : ChangeDetectionBehaviour(new PostgreSqlDatabase(postgres));

public sealed class PostgresKeyQueryTests(PostgreSqlFixture postgres)
    : KeyQueryBehaviour(new PostgreSqlDatabase(postgres));

public sealed class PostgresStoreTests(PostgreSqlFixture postgres)
    : StoreBehaviour(new PostgreSqlDatabase(postgres));

public sealed class PostgresMixedSaveTests(PostgreSqlFixture postgres)
    : MixedSaveBehaviour(new PostgreSqlDatabase(postgres));

public sealed class PostgresMixedSaveUniqueViolationTests(PostgreSqlFixture postgres)
    : MixedSaveUniqueViolationBehaviour(new PostgreSqlDatabase(postgres));

public sealed class PostgresVersionedReadRepairTests(PostgreSqlFixture postgres)
    : VersionedReadRepairBehaviour(new PostgreSqlDatabase(postgres));

public sealed class PostgresRegenerationContentionTests(PostgreSqlFixture postgres)
    : RegenerationContentionBehaviour(new PostgreSqlDatabase(postgres));

public sealed class PostgresRebuildCancellationTests(PostgreSqlFixture postgres)
    : RebuildCancellationBehaviour(new PostgreSqlDatabase(postgres));

public sealed class PostgresRebuildSaveTests(PostgreSqlFixture postgres)
    : RebuildSaveBehaviour(new PostgreSqlDatabase(postgres));

public sealed class PostgresRebuildTests(PostgreSqlFixture postgres)
    : RebuildBehaviour(new PostgreSqlDatabase(postgres));

public sealed class PostgresKeyConfigurationTests(PostgreSqlFixture postgres)
    : KeyConfigurationBehaviour(new PostgreSqlDatabase(postgres));

public sealed class PostgresRegenerationRetryTests(PostgreSqlFixture postgres)
    : RegenerationRetryBehaviour(new PostgreSqlDatabase(postgres));

public sealed class PostgresHistoryReadRetryTests(PostgreSqlFixture postgres)
    : HistoryReadRetryBehaviour(new PostgreSqlDatabase(postgres));

public sealed class PostgresRegenerationConnectionTests(PostgreSqlFixture postgres)
    : RegenerationConnectionBehaviour(new PostgreSqlDatabase(postgres));

public sealed class PostgresReadCancellationTests(PostgreSqlFixture postgres)
    : ServerReadCancellationBehaviour(new PostgreSqlDatabase(postgres));

public sealed class PostgresRegenerationCancellationTests(PostgreSqlFixture postgres)
    : ServerRegenerationCancellationBehaviour(new PostgreSqlDatabase(postgres));

// The committed feed's shared behaviour on PostgreSQL. PostgreSQL-only behaviour (transaction
// grouping, snapshot visibility, advisory turn locks, writer fencing) is in FeedTests and
// FeedRecoveryTests.
public sealed class PostgresFeedReadTests(PostgreSqlFixture postgres)
    : FeedReadBehaviour(new PostgresFeedHarness(postgres));

public sealed class PostgresFeedProjectionTests(PostgreSqlFixture postgres)
    : FeedProjectionBehaviour(new PostgresFeedHarness(postgres));

public sealed class PostgresFeedRetryTests(PostgreSqlFixture postgres)
    : FeedRetryBehaviour(new PostgresFeedHarness(postgres));

public sealed class PostgresFeedSourceTests(PostgreSqlFixture postgres)
    : FeedSourceBehaviour(new PostgresFeedHarness(postgres));

public sealed class PostgresFeedTimeoutTests(PostgreSqlFixture postgres)
    : FeedTimeoutBehaviour(new PostgresFeedHarness(postgres));

public sealed class PostgresFeedCheckpointTests(PostgreSqlFixture postgres)
    : FeedCheckpointBehaviour(new PostgresFeedHarness(postgres));

// A turn tries the advisory lock, starts and reads the checkpoint, reads the page and advances the
// checkpoint. An activation tries the lock, reads the checkpoint, the head, the active generation and
// whether entries follow, and writes the generation.
public sealed class PostgresFeedStatementTests(PostgreSqlFixture postgres)
    : FeedStatementBehaviour(
        new PostgresFeedHarness(postgres),
        new Dictionary<string, int>
        {
            ["read"] = 1,
            ["project"] = 5,
            ["activate"] = 6,
        }
    )
{
    protected override async Task<FailingSession> OpenFailingAsync(string connection) =>
        await FailingNpgsqlSession.OpenAsync(connection, Token);
}
