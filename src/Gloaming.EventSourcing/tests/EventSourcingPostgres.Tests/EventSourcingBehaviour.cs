using Gloaming.EventSourcing.TestSupport;
using Gloaming.EventSourcing.TestSupport.Storage;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.EventSourcing.Postgres.Tests;

public sealed class PostgresEventHistoryReaderTests(PostgreSqlFixture postgres)
    : EventHistoryReaderTests(new PostgreSqlDatabase(postgres));

public sealed class PostgresChangeDetectionTests(PostgreSqlFixture postgres)
    : ChangeDetectionTests(new PostgreSqlDatabase(postgres));

public sealed class PostgresKeyQueryTests(PostgreSqlFixture postgres)
    : KeyQueryTests(new PostgreSqlDatabase(postgres));

public sealed class PostgresStoreTests(PostgreSqlFixture postgres)
    : StoreTests(new PostgreSqlDatabase(postgres));

public sealed class PostgresMixedSaveTests(PostgreSqlFixture postgres)
    : MixedSaveTests(new PostgreSqlDatabase(postgres));

public sealed class PostgresMixedSaveUniqueViolationTests(PostgreSqlFixture postgres)
    : MixedSaveUniqueViolationTests(new PostgreSqlDatabase(postgres));

public sealed class PostgresVersionedReadRepairTests(PostgreSqlFixture postgres)
    : VersionedReadRepairTests(new PostgreSqlDatabase(postgres));

public sealed class PostgresRegenerationContentionTests(PostgreSqlFixture postgres)
    : RegenerationContentionTests(new PostgreSqlDatabase(postgres));

public sealed class PostgresRebuildCancellationTests(PostgreSqlFixture postgres)
    : RebuildCancellationTests(new PostgreSqlDatabase(postgres));

public sealed class PostgresRebuildSaveTests(PostgreSqlFixture postgres)
    : RebuildSaveTests(new PostgreSqlDatabase(postgres));

public sealed class PostgresRebuildTests(PostgreSqlFixture postgres)
    : RebuildTests(new PostgreSqlDatabase(postgres));

public sealed class PostgresKeyConfigurationTests(PostgreSqlFixture postgres)
    : KeyConfigurationTests(new PostgreSqlDatabase(postgres));

public sealed class PostgresRegenerationConnectionTests(PostgreSqlFixture postgres)
    : RegenerationConnectionTests(new PostgreSqlDatabase(postgres));
