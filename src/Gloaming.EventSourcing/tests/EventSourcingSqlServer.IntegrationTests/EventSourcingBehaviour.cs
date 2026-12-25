using Gloaming.EventSourcing.TestSupport;
using Gloaming.EventSourcing.TestSupport.Storage;
using Gloaming.Tests.Infrastructure;

// Share the container, while each test creates its own database.
[assembly: AssemblyFixture(typeof(SqlServerFixture))]

namespace Gloaming.EventSourcing.SqlServer.IntegrationTests;

// MixedSaveUniqueViolationTests is not derived here. In a batch SQL Server's EF provider can report
// another row than the one whose insert failed, so a unique violation in the consumer's own table, in a save
// that appends events, is taken for a stream conflict. SqlServerMixedSaveTests holds that limit and
// its remedy.

// READ_COMMITTED_SNAPSHOT on, the default on Azure SQL Database: reads see row versions.
public sealed class SqlServerAppendTests(SqlServerFixture sqlServer)
    : AppendTests(new SqlServerDatabase(sqlServer));

public sealed class SqlServerStoreTests(SqlServerFixture sqlServer)
    : StoreTests(new SqlServerDatabase(sqlServer));

public sealed class SqlServerVersionedReadRepairTests(SqlServerFixture sqlServer)
    : VersionedReadRepairTests(new SqlServerDatabase(sqlServer));

public sealed class SqlServerRegenerationContentionTests(SqlServerFixture sqlServer)
    : RegenerationContentionTests(new SqlServerDatabase(sqlServer));

public sealed class SqlServerEventHistoryReaderTests(SqlServerFixture sqlServer)
    : EventHistoryReaderTests(new SqlServerDatabase(sqlServer));

public sealed class SqlServerChangeDetectionTests(SqlServerFixture sqlServer)
    : ChangeDetectionTests(new SqlServerDatabase(sqlServer));

public sealed class SqlServerKeyConfigurationTests(SqlServerFixture sqlServer)
    : KeyConfigurationTests(new SqlServerDatabase(sqlServer));

public sealed class SqlServerKeyQueryTests(SqlServerFixture sqlServer)
    : KeyQueryTests(new SqlServerDatabase(sqlServer));

public sealed class SqlServerRebuildCancellationTests(SqlServerFixture sqlServer)
    : RebuildCancellationTests(new SqlServerDatabase(sqlServer));

public sealed class SqlServerRebuildSaveTests(SqlServerFixture sqlServer)
    : RebuildSaveTests(new SqlServerDatabase(sqlServer));

public sealed class SqlServerRebuildTests(SqlServerFixture sqlServer)
    : RebuildTests(new SqlServerDatabase(sqlServer));

public sealed class SqlServerRegenerationTests(SqlServerFixture sqlServer)
    : RegenerationTests(new SqlServerDatabase(sqlServer));

public sealed class SqlServerRegenerationConnectionTests(SqlServerFixture sqlServer)
    : RegenerationConnectionTests(new SqlServerDatabase(sqlServer));

public sealed class SqlServerEndedTransactionReadTests(SqlServerFixture sqlServer)
    : EndedTransactionReadTests(new SqlServerDatabase(sqlServer));

// READ_COMMITTED_SNAPSHOT off, SQL Server's default for a new database: reads take shared locks
// and wait for a writer's open transaction, and one statement reads no snapshot. Only a second
// open session can tell the difference, so only the classes that open one are derived again:
// these two and SqlServerLockingCompetingWriterTests.
public sealed class SqlServerLockingRegenerationContentionTests(SqlServerFixture sqlServer)
    : RegenerationContentionTests(new SqlServerDatabase(sqlServer, readCommittedSnapshot: false));

public sealed class SqlServerLockingRebuildCancellationTests(SqlServerFixture sqlServer)
    : RebuildCancellationTests(new SqlServerDatabase(sqlServer, readCommittedSnapshot: false));
