using Gloaming.EventSourcing.TestSupport;
using Gloaming.EventSourcing.TestSupport.Storage;
using Gloaming.Tests.Infrastructure;

// Share the container, while each test creates its own database.
[assembly: AssemblyFixture(typeof(SqlServerFixture))]

namespace Gloaming.EventSourcing.SqlServer.IntegrationTests;

public sealed class SqlServerAppendTests(SqlServerFixture sqlServer)
    : AppendTests(new SqlServerDatabase(sqlServer));

public sealed class SqlServerConcurrencyTests(SqlServerFixture sqlServer)
    : ConcurrencyTests(new SqlServerDatabase(sqlServer));

public sealed class SqlServerEventHistoryReaderTests(SqlServerFixture sqlServer)
    : EventHistoryReaderTests(new SqlServerDatabase(sqlServer));

public sealed class SqlServerGuardTests(SqlServerFixture sqlServer)
    : GuardTests(new SqlServerDatabase(sqlServer));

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

public sealed class SqlServerSaveAdmissionTests(SqlServerFixture sqlServer)
    : SaveAdmissionTests(new SqlServerDatabase(sqlServer));
