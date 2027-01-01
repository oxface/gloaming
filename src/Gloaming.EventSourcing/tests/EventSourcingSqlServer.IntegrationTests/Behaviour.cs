using Gloaming.EventSourcing.EventStoreBehaviour;
using Gloaming.EventSourcing.EventStoreBehaviour.Storage;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.EventSourcing.SqlServer.IntegrationTests;

// MixedSaveUniqueViolationBehaviour is not derived here. In a batch SQL Server's EF provider can
// report another row than the one whose insert failed, so a unique violation in the consumer's own
// table, in a save that appends events, is taken for a stream conflict. SqlServerMixedSaveTests
// holds that limit and its remedy.

// READ_COMMITTED_SNAPSHOT on, the default on Azure SQL Database: reads see row versions.
public sealed class SqlServerAppendTests(SqlServerFixture sqlServer)
    : AppendBehaviour(new SqlServerDatabase(sqlServer));

public sealed class SqlServerStoreTests(SqlServerFixture sqlServer)
    : StoreBehaviour(new SqlServerDatabase(sqlServer));

public sealed class SqlServerVersionedReadRepairTests(SqlServerFixture sqlServer)
    : VersionedReadRepairBehaviour(new SqlServerDatabase(sqlServer));

public sealed class SqlServerRegenerationContentionTests(SqlServerFixture sqlServer)
    : RegenerationContentionBehaviour(new SqlServerDatabase(sqlServer));

public sealed class SqlServerEventHistoryReaderTests(SqlServerFixture sqlServer)
    : EventHistoryReaderBehaviour(new SqlServerDatabase(sqlServer));

public sealed class SqlServerStateRowCopyTests(SqlServerFixture sqlServer)
    : StateRowCopyBehaviour(new SqlServerDatabase(sqlServer));

public sealed class SqlServerChangeDetectionTests(SqlServerFixture sqlServer)
    : ChangeDetectionBehaviour(new SqlServerDatabase(sqlServer));

public sealed class SqlServerKeyConfigurationTests(SqlServerFixture sqlServer)
    : KeyConfigurationBehaviour(new SqlServerDatabase(sqlServer));

public sealed class SqlServerKeyQueryTests(SqlServerFixture sqlServer)
    : KeyQueryBehaviour(new SqlServerDatabase(sqlServer));

public sealed class SqlServerRebuildCancellationTests(SqlServerFixture sqlServer)
    : RebuildCancellationBehaviour(new SqlServerDatabase(sqlServer));

public sealed class SqlServerRebuildSaveTests(SqlServerFixture sqlServer)
    : RebuildSaveBehaviour(new SqlServerDatabase(sqlServer));

public sealed class SqlServerRebuildTests(SqlServerFixture sqlServer)
    : RebuildBehaviour(new SqlServerDatabase(sqlServer));

public sealed class SqlServerRegenerationTests(SqlServerFixture sqlServer)
    : RegenerationBehaviour(new SqlServerDatabase(sqlServer));

public sealed class SqlServerRegenerationRetryTests(SqlServerFixture sqlServer)
    : RegenerationRetryBehaviour(new SqlServerDatabase(sqlServer));

public sealed class SqlServerHistoryReadRetryTests(SqlServerFixture sqlServer)
    : HistoryReadRetryBehaviour(new SqlServerDatabase(sqlServer));

public sealed class SqlServerRegenerationConnectionTests(SqlServerFixture sqlServer)
    : RegenerationConnectionBehaviour(new SqlServerDatabase(sqlServer));

public sealed class SqlServerRegenerationCancellationTests(SqlServerFixture sqlServer)
    : ServerRegenerationCancellationBehaviour(new SqlServerDatabase(sqlServer));

// READ_COMMITTED_SNAPSHOT off, SQL Server's default for a new database: reads take shared locks
// and wait for a writer's open transaction, and one statement reads no snapshot. Only a second
// open session can tell the difference, so only the classes that open one are derived again.
public sealed class SqlServerLockingRegenerationContentionTests(SqlServerFixture sqlServer)
    : RegenerationContentionBehaviour(
        new SqlServerDatabase(sqlServer, readCommittedSnapshot: false)
    );

public sealed class SqlServerLockingRebuildCancellationTests(SqlServerFixture sqlServer)
    : RebuildCancellationBehaviour(new SqlServerDatabase(sqlServer, readCommittedSnapshot: false));

public sealed class SqlServerLockingCompetingWriterTests(SqlServerFixture sqlServer)
    : CompetingWriterBehaviour(new SqlServerDatabase(sqlServer, readCommittedSnapshot: false));
