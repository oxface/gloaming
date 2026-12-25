using Gloaming.EventSourcing.EventStoreBehaviour;
using Gloaming.EventSourcing.EventStoreBehaviour.Storage;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.EventSourcing.Postgres.Tests;

public sealed class PostgresEventHistoryReaderTests(PostgreSqlFixture postgres)
    : EventHistoryReaderBehaviour(new PostgreSqlDatabase(postgres));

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

public sealed class PostgresRegenerationConnectionTests(PostgreSqlFixture postgres)
    : RegenerationConnectionBehaviour(new PostgreSqlDatabase(postgres));

public sealed class PostgresReadCancellationTests(PostgreSqlFixture postgres)
    : ServerReadCancellationBehaviour(new PostgreSqlDatabase(postgres));

public sealed class PostgresRegenerationCancellationTests(PostgreSqlFixture postgres)
    : ServerRegenerationCancellationBehaviour(new PostgreSqlDatabase(postgres));
