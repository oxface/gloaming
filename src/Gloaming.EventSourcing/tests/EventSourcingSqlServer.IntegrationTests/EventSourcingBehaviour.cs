using Gloaming.EventSourcing.TestSupport;
using Gloaming.EventSourcing.TestSupport.Storage;
using Gloaming.Tests.Infrastructure;

// Share the container, while each test creates its own database.
[assembly: AssemblyFixture(typeof(SqlServerFixture))]

namespace Gloaming.EventSourcing.SqlServer.IntegrationTests;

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

public sealed class SqlServerRegistrationTests(SqlServerFixture sqlServer)
    : RegistrationTests(new SqlServerDatabase(sqlServer));

// READ_COMMITTED_SNAPSHOT off, SQL Server's default for a new database: reads take shared locks
// and wait for a writer's open transaction, and one statement reads no snapshot.
public sealed class SqlServerLockingAppendTests(SqlServerFixture sqlServer)
    : AppendTests(new SqlServerDatabase(sqlServer, readCommittedSnapshot: false));

public sealed class SqlServerLockingStoreTests(SqlServerFixture sqlServer)
    : StoreTests(new SqlServerDatabase(sqlServer, readCommittedSnapshot: false));

public sealed class SqlServerLockingRegenerationContentionTests(SqlServerFixture sqlServer)
    : RegenerationContentionTests(new SqlServerDatabase(sqlServer, readCommittedSnapshot: false));

public sealed class SqlServerLockingEventHistoryReaderTests(SqlServerFixture sqlServer)
    : EventHistoryReaderTests(new SqlServerDatabase(sqlServer, readCommittedSnapshot: false));

public sealed class SqlServerLockingChangeDetectionTests(SqlServerFixture sqlServer)
    : ChangeDetectionTests(new SqlServerDatabase(sqlServer, readCommittedSnapshot: false));

public sealed class SqlServerLockingKeyConfigurationTests(SqlServerFixture sqlServer)
    : KeyConfigurationTests(new SqlServerDatabase(sqlServer, readCommittedSnapshot: false));

public sealed class SqlServerLockingKeyQueryTests(SqlServerFixture sqlServer)
    : KeyQueryTests(new SqlServerDatabase(sqlServer, readCommittedSnapshot: false));

public sealed class SqlServerLockingRebuildCancellationTests(SqlServerFixture sqlServer)
    : RebuildCancellationTests(new SqlServerDatabase(sqlServer, readCommittedSnapshot: false));

public sealed class SqlServerLockingRebuildSaveTests(SqlServerFixture sqlServer)
    : RebuildSaveTests(new SqlServerDatabase(sqlServer, readCommittedSnapshot: false));

public sealed class SqlServerLockingRebuildTests(SqlServerFixture sqlServer)
    : RebuildTests(new SqlServerDatabase(sqlServer, readCommittedSnapshot: false));

public sealed class SqlServerLockingRegenerationTests(SqlServerFixture sqlServer)
    : RegenerationTests(new SqlServerDatabase(sqlServer, readCommittedSnapshot: false));

public sealed class SqlServerLockingRegistrationTests(SqlServerFixture sqlServer)
    : RegistrationTests(new SqlServerDatabase(sqlServer, readCommittedSnapshot: false));
