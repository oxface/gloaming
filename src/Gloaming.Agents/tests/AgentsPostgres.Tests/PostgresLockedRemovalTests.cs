using System.Data;
using Gloaming.Agents.Behaviour;
using Gloaming.Samples.AgentPersistenceDemo;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Agents.Postgres.Tests;

// Why the guide has the job read what is current from a view that was taken after it got the lock. A turn
// that holds the lock goes back from the third checkpoint to the first, while the job waits for it.
public sealed class PostgresLockedRemovalTests(PostgreSqlFixture postgres)
    : CheckpointRemovalProof(new PostgreSqlDatabase(postgres))
{
    // At the other levels the wait itself takes the view, so the job names the third checkpoint.
    [Theory]
    [InlineData(IsolationLevel.ReadCommitted, false, "1,4")]
    [InlineData(IsolationLevel.RepeatableRead, false, "3,4")]
    [InlineData(IsolationLevel.Serializable, false, "3,4")]
    [InlineData(IsolationLevel.RepeatableRead, true, "1,4")]
    [InlineData(IsolationLevel.Serializable, true, "1,4")]
    public async Task CurrentCheckpoint_ChangedWhileTheJobWaitsForTheLock_StaysOnlyWithALaterView(
        IsolationLevel level,
        bool lockFirst,
        string left
    )
    {
        var connection = await DatabaseAsync();
        await using var turn = Open(connection);
        var first = await WriteAsync(turn, "1", 1);
        await WriteAsync(turn, "2", 2);
        var third = await WriteAsync(turn, "3", 3);
        await WriteAsync(turn, "4", 4);
        var current = new DocumentHead
        {
            SessionId = third.SessionId,
            CheckpointId = third.CheckpointId,
        };
        turn.Add(current);
        await turn.SaveChangesAsync(Token);
        await using var changing = await turn.Database.BeginTransactionAsync(Token);
        await turn.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(866)", Token);

        var job = RemoveUnderTheLockAsync(connection, level, lockFirst);
        await Provider.WaitForBlockedSessionAsync(connection, Token);
        current.CheckpointId = first.CheckpointId;
        await turn.SaveChangesAsync(Token);
        await changing.CommitAsync(Token);

        Assert.Equal(2, await job);
        Assert.Equal(left.Split(','), await RemainingAsync(connection));
    }

    private async Task<int> RemoveUnderTheLockAsync(
        string connection,
        IsolationLevel level,
        bool lockFirst
    )
    {
        await using var database = Open(connection);
        await database.Database.OpenConnectionAsync(Token);
        // The lock of the session, which outlives a transaction. It ends with the connection.
        if (lockFirst)
            await database.Database.ExecuteSqlAsync($"SELECT pg_advisory_lock(866)", Token);

        await using var transaction = await database.Database.BeginTransactionAsync(level, Token);
        if (!lockFirst)
            await database.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(866)", Token);

        var current = await database.Set<DocumentHead>().SingleAsync(Token);
        int deleted = await RemoveAsync(
            database,
            before: 50,
            current: [new(current.SessionId, current.CheckpointId)]
        );
        await transaction.CommitAsync(Token);
        return deleted;
    }
}
