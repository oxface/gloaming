using System.Text.Json;
using Gloaming.Agents.Workflows.EntityFrameworkCore;
using Gloaming.Samples.AgentPersistenceDemo;
using Gloaming.Tests.Infrastructure;
using Microsoft.Agents.AI.Workflows;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using IsolationLevel = System.Data.IsolationLevel;

namespace Gloaming.Agents.Behaviour;

// What the proofs of checkpoints around a removal share. Times are minutes after the start, and a
// checkpoint is known by its text.
public abstract class CheckpointRemovalProof(TestDatabase provider) : PersistenceProof(provider)
{
    protected static DateTimeOffset Minute(int minute) =>
        new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero).AddMinutes(minute);

    protected static async Task<CheckpointInfo> WriteAsync(
        DemoContext database,
        string text,
        int minute,
        string session = "session",
        string conversation = "document",
        CheckpointInfo? parent = null
    ) =>
        await new EfCheckpointStore<DemoContext>(
            database,
            database.Contexts,
            database.Partition,
            conversation,
            timeProvider: new FixedTime(Minute(minute)),
            cancellationToken: Token
        ).CreateCheckpointAsync(session, JsonSerializer.SerializeToElement(text), parent);

    protected static Task<int> RemoveAsync(
        DemoContext database,
        int before,
        int keepNewest = 1,
        int batchSize = 1000,
        string conversation = "document",
        CheckpointInfo[]? current = null,
        CancellationToken? cancellationToken = null
    ) =>
        AgentCheckpointRetention.DeleteBatchAsync(
            database,
            database.Partition,
            conversation,
            current ?? [],
            keepNewest,
            Minute(before),
            batchSize,
            cancellationToken ?? Token
        );

    // The same in a transaction of its own.
    protected async Task<int> RemoveAndCommitAsync(
        string connection,
        int before,
        int keepNewest = 1,
        int batchSize = 1000,
        string conversation = "document",
        params CheckpointInfo[] current
    )
    {
        await using var database = Open(connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        int deleted = await RemoveAsync(
            database,
            before,
            keepNewest,
            batchSize,
            conversation,
            current
        );
        await transaction.CommitAsync(Token);
        return deleted;
    }

    // The texts of a conversation's checkpoints, in the order of the store's index.
    protected async Task<string[]> RemainingAsync(
        string connection,
        string conversation = "document",
        string partition = "demo"
    )
    {
        await using var database = Open(connection, partition);
        return await database
            .Set<AgentCheckpoint>()
            .Where(x => x.PartitionKey == partition && x.ConversationKey == conversation)
            .OrderBy(x => x.SessionId)
            .ThenBy(x => x.Sequence)
            .Select(x => x.Payload.Replace("\"", ""))
            .ToArrayAsync(Token);
    }

    // Stores "first", and then "second" and "third" after the late transaction has read. Removes what was
    // recorded before the cutoff, and then has the late one store "late". Returns the refusal, or null
    // when it was stored.
    protected async Task<Exception?> WriteFromAnOlderViewAsync(
        string connection,
        Func<DemoContext, Task<IDbContextTransaction>> beginLate,
        int before = 50
    )
    {
        await WriteAndCommitAsync(connection, "first", 1);
        await using var late = Open(connection);
        await using var writing = await beginLate(late);
        Assert.Single(await Checkpoints(late, Token).RetrieveIndexAsync("session"));
        await FollowAsync(connection, before);

        return await FinishAsync(writing, WriteAsync(late, "late", 100));
    }

    // The same at ReadCommitted, with a late write that has already chosen its sequence when the others
    // start.
    protected async Task<Exception?> WriteBesideOthersAsync(string connection, int before = 50)
    {
        await WriteAndCommitAsync(connection, "first", 1);
        var gate = new SaveGate();
        await using var late = new DemoContext(Options(connection, gate));
        await using var writing = await late.Database.BeginTransactionAsync(
            IsolationLevel.ReadCommitted,
            Token
        );
        var write = WriteAsync(late, "late", 100);
        // A write that fails before its save never reaches the gate.
        await await Task.WhenAny(gate.Reached, write);
        try
        {
            await FollowAsync(connection, before);
        }
        finally
        {
            gate.Open();
            await ((Task)write).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        return await FinishAsync(writing, write);
    }

    protected async Task<CheckpointInfo> WriteAndCommitAsync(
        string connection,
        string text,
        int minute
    )
    {
        await using var database = Open(connection);
        return await WriteAsync(database, text, minute);
    }

    private async Task FollowAsync(string connection, int before)
    {
        await WriteAndCommitAsync(connection, "second", 2);
        await WriteAndCommitAsync(connection, "third", 3);
        Assert.NotEqual(0, await RemoveAndCommitAsync(connection, before));
    }

    private static async Task<Exception?> FinishAsync(
        IDbContextTransaction writing,
        Task<CheckpointInfo> write
    )
    {
        var refused = await Record.ExceptionAsync(() => write);
        if (refused is null)
            await writing.CommitAsync(Token);

        return refused;
    }
}
