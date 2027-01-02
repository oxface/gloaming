using Gloaming.Agents.Behaviour;
using Gloaming.Samples.AgentPersistenceDemo;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Agents.SqlServer.IntegrationTests;

public sealed class SqlServerSampleDocumentTests(SqlServerFixture sqlServer)
    : ServerSampleDocumentBehaviour(new SqlServerDatabase(sqlServer))
{
    // sp_getapplock reports a refused lock as a negative return value rather than an error (-1
    // timeout, -2 cancelled, -3 deadlock victim, -999 call error), so the caller's work would
    // otherwise run unlocked.
    protected override async Task LockDocumentAsync(
        DemoContext database,
        CancellationToken cancellationToken
    )
    {
        // Not composed, so the batch runs as written inside the context's transaction.
        var granted = (
            await database
                .Database.SqlQueryRaw<int>(
                    """
                    DECLARE @result int;
                    EXEC @result = sp_getapplock @Resource = N'48201029', @LockMode = N'Exclusive',
                        @LockOwner = N'Transaction';
                    SELECT @result AS [Value]
                    """
                )
                .ToListAsync(cancellationToken)
        ).Single();
        if (granted < 0)
            throw new InvalidOperationException(
                $"SQL Server refused the document lock: sp_getapplock returned {granted}."
            );
    }

    protected override void AssertLockRefused(Exception refused) =>
        Assert.IsType<InvalidOperationException>(refused);
}

public sealed class SqlServerWorkflowTests(SqlServerFixture sqlServer)
    : WorkflowBehaviour(new SqlServerDatabase(sqlServer));

public sealed class SqlServerHistoryTests(SqlServerFixture sqlServer)
    : HistoryBehaviour(new SqlServerDatabase(sqlServer));

public sealed class SqlServerCheckpointTests(SqlServerFixture sqlServer)
    : CheckpointBehaviour(new SqlServerDatabase(sqlServer));

public sealed class SqlServerStoreWriteTests(SqlServerFixture sqlServer)
    : StoreWriteBehaviour(new SqlServerDatabase(sqlServer));

public sealed class SqlServerStoreTransactionTests(SqlServerFixture sqlServer)
    : StoreTransactionBehaviour(new SqlServerDatabase(sqlServer));

public sealed class SqlServerStoreCancellationTests(SqlServerFixture sqlServer)
    : ServerStoreCancellationBehaviour(new SqlServerDatabase(sqlServer));

public sealed class SqlServerColumnTests(SqlServerFixture sqlServer)
    : ServerColumnBehaviour(new SqlServerDatabase(sqlServer));

public sealed class SqlServerCheckpointBudgetTests(SqlServerFixture sqlServer)
    : CheckpointBudgetBehaviour(new SqlServerDatabase(sqlServer));

public sealed class SqlServerHistoryBudgetTests(SqlServerFixture sqlServer)
    : HistoryBudgetBehaviour(new SqlServerDatabase(sqlServer));

public sealed class SqlServerSaveGuardTests(SqlServerFixture sqlServer)
    : SaveGuardBehaviour(new SqlServerDatabase(sqlServer));

public sealed class SqlServerCompetingAppendTests(SqlServerFixture sqlServer)
    : CompetingAppendBehaviour(new SqlServerDatabase(sqlServer));

public sealed class SqlServerDuplicateSequenceTests(SqlServerFixture sqlServer)
    : DuplicateSequenceBehaviour(new SqlServerDatabase(sqlServer));

public sealed class SqlServerTranscriptRemovalTests(SqlServerFixture sqlServer)
    : TranscriptRemovalBehaviour(new SqlServerDatabase(sqlServer));

public sealed class SqlServerConversationHeadTests(SqlServerFixture sqlServer)
    : ServerConversationHeadBehaviour(new SqlServerDatabase(sqlServer));

public sealed class SqlServerCheckpointRemovalTests(SqlServerFixture sqlServer)
    : CheckpointRemovalBehaviour(new SqlServerDatabase(sqlServer));

public sealed class SqlServerHistoryRemovalTests(SqlServerFixture sqlServer)
    : HistoryRemovalBehaviour(new SqlServerDatabase(sqlServer));

public sealed class SqlServerWorkflowRemovalTests(SqlServerFixture sqlServer)
    : WorkflowRemovalBehaviour(new SqlServerDatabase(sqlServer));

public sealed class SqlServerHeldRowRemovalTests(SqlServerFixture sqlServer)
    : HeldRowRemovalBehaviour(new SqlServerDatabase(sqlServer));
