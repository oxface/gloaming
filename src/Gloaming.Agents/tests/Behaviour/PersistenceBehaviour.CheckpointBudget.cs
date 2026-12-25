using System.Text.Json;
using Gloaming.Agents.Workflows;
using Gloaming.Agents.Workflows.EntityFrameworkCore;
using Gloaming.Samples.AgentPersistenceDemo;
using Microsoft.Agents.AI.Workflows;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Agents.Behaviour;

public abstract partial class PersistenceBehaviour
{
    private const int DefaultCheckpointBudget = 8 * 1024 * 1024;

    // "Å" is one UTF-16 code unit and two UTF-8 bytes, so a length-based measure would admit
    // the over-budget value.
    private static JsonDocument Checkpoint(int bytes) =>
        JsonDocument.Parse(
            "\"" + new string('Å', (bytes - 2) / 2) + new string('x', (bytes - 2) % 2) + "\""
        );

    [Fact]
    public async Task Checkpoint_AtTheBudgetOrOneUtf8ByteOver_IsAdmittedOnlyAtTheBudget()
    {
        const int budget = 4096;
        var connection = await DatabaseAsync();
        using var within = Checkpoint(budget);
        using var beyond = Checkpoint(budget + 1);
        CheckpointInfo stored;
        await using (var database = Open(connection))
        {
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            var store = new EfCheckpointStore<DemoContext>(
                database,
                database.Contexts,
                "demo",
                "document",
                maxCheckpointBytes: budget,
                cancellationToken: Token
            );
            stored = await store.CreateCheckpointAsync("session", within.RootElement);
            var pending = new DocumentHead { Id = "pending" };
            database.Add(pending);

            var refused = await Assert.ThrowsAsync<AgentCheckpointTooLargeException>(async () =>
                await store.CreateCheckpointAsync("session", beyond.RootElement, stored)
            );

            Assert.Equal(budget + 1, refused.Bytes);
            Assert.Equal(budget, refused.MaxBytes);
            Assert.DoesNotContain(database.ChangeTracker.Entries<AgentCheckpoint>(), x =>
                x.State != EntityState.Unchanged
            );
            Assert.Equal(EntityState.Added, database.Entry(pending).State);
            Assert.Empty(await database.Set<DocumentHead>().AsNoTracking().ToArrayAsync(Token));
            await transaction.CommitAsync(Token);
        }

        await using var fresh = Open(connection);
        var reader = new EfCheckpointStore<DemoContext>(
            fresh,
            fresh.Contexts,
            "demo",
            "document",
            cancellationToken: Token
        );
        Assert.Equal(
            stored.CheckpointId,
            Assert.Single(await reader.RetrieveIndexAsync("session")).CheckpointId
        );
        Assert.Equal(
            within.RootElement.GetRawText(),
            (await reader.RetrieveCheckpointAsync("session", stored)).GetRawText()
        );
    }

    [Fact]
    public async Task Checkpoint_AtTheDefaultBudgetOrOneByteOver_IsAdmittedOnlyAtEightMiB()
    {
        await using var database = Open(await DatabaseAsync());
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        var store = new EfCheckpointStore<DemoContext>(
            database,
            database.Contexts,
            "demo",
            "document",
            cancellationToken: Token
        );
        using var within = Checkpoint(DefaultCheckpointBudget);
        using var beyond = Checkpoint(DefaultCheckpointBudget + 1);

        await store.CreateCheckpointAsync("session", within.RootElement);
        var refused = await Assert.ThrowsAsync<AgentCheckpointTooLargeException>(async () =>
            await store.CreateCheckpointAsync("session", beyond.RootElement)
        );

        Assert.Equal(DefaultCheckpointBudget + 1, refused.Bytes);
        Assert.Equal(DefaultCheckpointBudget, refused.MaxBytes);
        Assert.Single(await database.Set<AgentCheckpoint>().AsNoTracking().ToArrayAsync(Token));
    }

    [Fact]
    public async Task OverBudgetCheckpoint_InAWorkflowTurn_IsRejectedAndLeavesNoCheckpointRow()
    {
        var connection = await DatabaseAsync();
        await using var database = Open(connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        var store = new EfCheckpointStore<DemoContext>(
            database,
            database.Contexts,
            "demo",
            "document",
            maxCheckpointBytes: 64,
            cancellationToken: Token
        );

        var thrown = await Assert.ThrowsAnyAsync<Exception>(() =>
            NativeWorkflowExecution.StartAsync(
                DemoWorkflow.Build(database, new RecordingClient()),
                new DraftInput("budget"),
                NativeWorkflowExecution.Checkpoints(store),
                cancellationToken: Token
            )
        );

        // MAF reports the store's refusal as a workflow failure, so the turn wraps it.
        Assert.IsType<WorkflowTurnFailedException>(thrown);
        var refused = Assert.IsType<AgentCheckpointTooLargeException>(thrown.GetBaseException());
        Assert.Equal(64, refused.MaxBytes);
        Assert.Empty(await database.Set<AgentCheckpoint>().AsNoTracking().ToArrayAsync(Token));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task CheckpointBudget_ZeroOrNegative_IsRejectedNamingItsParameter(int maxBytes)
    {
        await using var database = Open(await DatabaseAsync());

        var error = Assert.Throws<ArgumentOutOfRangeException>(() =>
            new EfCheckpointStore<DemoContext>(
                database,
                database.Contexts,
                "demo",
                "document",
                maxCheckpointBytes: maxBytes,
                cancellationToken: Token
            )
        );

        Assert.Equal("maxCheckpointBytes", error.ParamName);
    }
}
