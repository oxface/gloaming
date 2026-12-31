using Gloaming.Agents.Behaviour;
using Gloaming.Agents.Workflows;
using Gloaming.Agents.Workflows.EntityFrameworkCore;
using Gloaming.Samples.AgentPersistenceDemo;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Gloaming.Agents.Sqlite.Tests;

// The store has a token of its own, which the turn doesn't know. The database decides nothing
// here, so SQLite stands for all of them.
public sealed class SqliteTurnCancellationTests(SqliteFixture sqlite)
    : PersistenceProof(new SqliteDatabase(sqlite))
{
    [Fact]
    public async Task CheckpointWrite_CancelledByTheStoresOwnToken_FailsTheTurnAndStoresNoCheckpoint()
    {
        using var stores = new CancellationTokenSource();
        await using var database = new DemoContext(
            Options(await DatabaseAsync(), new CancelTheCheckpoint(stores))
        );

        var thrown = await Record.ExceptionAsync(() =>
            NativeWorkflowExecution.StartAsync(
                DemoWorkflow.Build(database, new RecordingClient()),
                new DraftInput("own token"),
                AdoptionJourney.Checkpoints(database, stores.Token),
                cancellationToken: Token
            )
        );

        var failure = Assert.IsType<WorkflowTurnFailedException>(thrown);
        Assert.Null(failure.ExecutorId);
        var cancelled = Assert.IsAssignableFrom<OperationCanceledException>(failure.InnerException);
        Assert.Equal(stores.Token, cancelled.CancellationToken);
        Assert.Equal(0, await CountAsync(database, "checkpoint"));
    }

    // Cancels while the store saves its row, before the statement.
    private sealed class CancelTheCheckpoint(CancellationTokenSource stores)
        : SaveChangesInterceptor
    {
        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            if (eventData.Context!.ChangeTracker.Entries<AgentCheckpoint>().Any())
                await stores.CancelAsync();

            return result;
        }
    }
}
