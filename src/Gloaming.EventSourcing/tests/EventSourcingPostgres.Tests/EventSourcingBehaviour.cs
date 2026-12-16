using Gloaming.EventSourcing.TestSupport;
using Gloaming.EventSourcing.TestSupport.Storage;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.EventSourcing.Postgres.Tests;

public sealed class PostgresEventHistoryReaderTests(PostgreSqlFixture postgres)
    : EventHistoryReaderTests(new PostgreSqlDatabase(postgres));

public sealed class PostgresGuardTests(PostgreSqlFixture postgres)
    : GuardTests(new PostgreSqlDatabase(postgres));

public sealed class PostgresKeyQueryTests(PostgreSqlFixture postgres)
    : KeyQueryTests(new PostgreSqlDatabase(postgres));

public sealed class PostgresRebuildCancellationTests(PostgreSqlFixture postgres)
    : RebuildCancellationTests(new PostgreSqlDatabase(postgres));

public sealed class PostgresRebuildSaveTests(PostgreSqlFixture postgres)
    : RebuildSaveTests(new PostgreSqlDatabase(postgres));

public sealed class PostgresRebuildTests(PostgreSqlFixture postgres)
    : RebuildTests(new PostgreSqlDatabase(postgres));

public sealed class PostgresRegistrationTests(PostgreSqlFixture postgres)
    : RegistrationTests(new PostgreSqlDatabase(postgres));

public sealed class PostgresSaveAdmissionTests(PostgreSqlFixture postgres)
    : SaveAdmissionTests(new PostgreSqlDatabase(postgres));

public sealed class PostgresKeyConfigurationTests(PostgreSqlFixture postgres)
    : KeyConfigurationTests(new PostgreSqlDatabase(postgres));
