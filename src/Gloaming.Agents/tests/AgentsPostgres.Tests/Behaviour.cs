using System.Data.Common;
using Gloaming.Agents.Behaviour;
using Gloaming.Samples.AgentPersistenceDemo;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.Agents.Postgres.Tests;

public sealed class PostgresSampleDocumentTests(PostgreSqlFixture postgres)
    : ServerSampleDocumentBehaviour(new PostgreSqlDatabase(postgres))
{
    protected override Task LockDocumentAsync(
        DemoContext database,
        CancellationToken cancellationToken
    ) => AdoptionJourney.LockAsync(database, cancellationToken);

    // lock_not_available: lock_timeout elapsed while waiting for the advisory lock.
    protected override void AssertLockRefused(Exception refused) =>
        Assert.Equal("55P03", Assert.IsAssignableFrom<DbException>(refused).SqlState);
}

public sealed class PostgresWorkflowTests(PostgreSqlFixture postgres)
    : WorkflowBehaviour(new PostgreSqlDatabase(postgres));

public sealed class PostgresHistoryTests(PostgreSqlFixture postgres)
    : HistoryBehaviour(new PostgreSqlDatabase(postgres));

public sealed class PostgresTranscriptTests(PostgreSqlFixture postgres)
    : ExactKeyTranscriptBehaviour(new PostgreSqlDatabase(postgres));

public sealed class PostgresCheckpointTests(PostgreSqlFixture postgres)
    : CheckpointBehaviour(new PostgreSqlDatabase(postgres));

public sealed class PostgresStoreWriteTests(PostgreSqlFixture postgres)
    : StoreWriteBehaviour(new PostgreSqlDatabase(postgres));

public sealed class PostgresStoreTransactionTests(PostgreSqlFixture postgres)
    : StoreTransactionBehaviour(new PostgreSqlDatabase(postgres));

public sealed class PostgresUnreadableStateTests(PostgreSqlFixture postgres)
    : UnreadableStateBehaviour(new PostgreSqlDatabase(postgres));

public sealed class PostgresStoreCancellationTests(PostgreSqlFixture postgres)
    : ServerStoreCancellationBehaviour(new PostgreSqlDatabase(postgres));

public sealed class PostgresColumnTests(PostgreSqlFixture postgres)
    : ServerColumnBehaviour(new PostgreSqlDatabase(postgres));

public sealed class PostgresCheckpointBudgetTests(PostgreSqlFixture postgres)
    : CheckpointBudgetBehaviour(new PostgreSqlDatabase(postgres));

public sealed class PostgresHistoryBudgetTests(PostgreSqlFixture postgres)
    : HistoryBudgetBehaviour(new PostgreSqlDatabase(postgres));

public sealed class PostgresSaveGuardTests(PostgreSqlFixture postgres)
    : SaveGuardBehaviour(new PostgreSqlDatabase(postgres));

public sealed class PostgresCompetingAppendTests(PostgreSqlFixture postgres)
    : CompetingAppendBehaviour(new PostgreSqlDatabase(postgres));

public sealed class PostgresDuplicateSequenceTests(PostgreSqlFixture postgres)
    : DuplicateSequenceBehaviour(new PostgreSqlDatabase(postgres));

public sealed class PostgresTranscriptRemovalTests(PostgreSqlFixture postgres)
    : TranscriptRemovalBehaviour(new PostgreSqlDatabase(postgres));

public sealed class PostgresConversationHeadTests(PostgreSqlFixture postgres)
    : ServerConversationHeadBehaviour(new PostgreSqlDatabase(postgres));

public sealed class PostgresCheckpointRemovalTests(PostgreSqlFixture postgres)
    : CheckpointRemovalBehaviour(new PostgreSqlDatabase(postgres));

public sealed class PostgresHistoryRemovalTests(PostgreSqlFixture postgres)
    : HistoryRemovalBehaviour(new PostgreSqlDatabase(postgres));

public sealed class PostgresWorkflowRemovalTests(PostgreSqlFixture postgres)
    : WorkflowRemovalBehaviour(new PostgreSqlDatabase(postgres));

public sealed class PostgresHeldRowRemovalTests(PostgreSqlFixture postgres)
    : HeldRowRemovalBehaviour(new PostgreSqlDatabase(postgres));
