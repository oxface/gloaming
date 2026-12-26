using System.Data.Common;
using Gloaming.Agents.Behaviour;
using Gloaming.Samples.AgentPersistenceDemo;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Agents.Sqlite.Tests;

// SQLite admits one writer and declares no column length, so CompetingAppendBehaviour and the
// behaviours named Server are not derived here. SqliteDuplicateSequenceTests and
// SqliteStoreCancellationTests prove what happens instead of an overlap and a lock wait.

public sealed class SqliteSampleDocumentTests(SqliteFixture sqlite)
    : SampleDocumentBehaviour(new SqliteDatabase(sqlite))
{
    // EF's SQLite provider begins IMMEDIATE transactions, which already hold the database's
    // single write lock until they end.
    protected override Task LockDocumentAsync(
        DemoContext database,
        CancellationToken cancellationToken
    ) => Task.CompletedTask;

    // BEGIN itself fails with the database's busy error once a one-second wait elapses.
    protected override async Task AssertSecondWriterRefusedAsync(string connection)
    {
        await using var blocked = Open(Provider.WithWriterWait(connection, 1));
        var refused = await Assert.ThrowsAnyAsync<DbException>(() =>
            blocked.Database.BeginTransactionAsync(Token)
        );
        Assert.True(Provider.IsWriterExcluded(refused), refused.ToString());
    }
}

public sealed class SqliteWorkflowTests(SqliteFixture sqlite)
    : WorkflowBehaviour(new SqliteDatabase(sqlite));

public sealed class SqliteHistoryTests(SqliteFixture sqlite)
    : HistoryBehaviour(new SqliteDatabase(sqlite));

public sealed class SqliteCheckpointTests(SqliteFixture sqlite)
    : CheckpointBehaviour(new SqliteDatabase(sqlite));

public sealed class SqliteTranscriptTests(SqliteFixture sqlite)
    : TranscriptBehaviour(new SqliteDatabase(sqlite));

public sealed class SqliteStoreWriteTests(SqliteFixture sqlite)
    : StoreWriteBehaviour(new SqliteDatabase(sqlite));

public sealed class SqliteStoreTransactionTests(SqliteFixture sqlite)
    : StoreTransactionBehaviour(new SqliteDatabase(sqlite));

public sealed class SqliteUnreadableStateTests(SqliteFixture sqlite)
    : UnreadableStateBehaviour(new SqliteDatabase(sqlite));

public sealed class SqliteColumnTests(SqliteFixture sqlite)
    : ColumnBehaviour(new SqliteDatabase(sqlite));

public sealed class SqliteCheckpointBudgetTests(SqliteFixture sqlite)
    : CheckpointBudgetBehaviour(new SqliteDatabase(sqlite));

public sealed class SqliteHistoryBudgetTests(SqliteFixture sqlite)
    : HistoryBudgetBehaviour(new SqliteDatabase(sqlite));

public sealed class SqliteSaveGuardTests(SqliteFixture sqlite)
    : SaveGuardBehaviour(new SqliteDatabase(sqlite));
