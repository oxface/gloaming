using System.Data;
using Gloaming.Agents.Behaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Agents.Postgres.Tests;

// Why the guide has the cutoff lie further back than twice the longest transaction that writes
// checkpoints. A cutoff at minute 50 breaks the rule, because the late transaction began to read before
// minute 2 and is still open.
public sealed class PostgresLateCheckpointTests(PostgreSqlFixture postgres)
    : CheckpointRemovalProof(new PostgreSqlDatabase(postgres))
{
    [Theory]
    [InlineData(IsolationLevel.RepeatableRead)]
    [InlineData(IsolationLevel.Serializable)]
    public async Task Write_FromAViewOlderThanARemovedCheckpoint_IsStoredBeforeTheNewerOneAndStays(
        IsolationLevel level
    )
    {
        var connection = await DatabaseAsync();

        Assert.Null(
            await WriteFromAnOlderViewAsync(connection, database =>
                database.Database.BeginTransactionAsync(level, Token)
            )
        );

        Assert.Equal(["late", "third"], await RemainingAsync(connection));
        // Its own time keeps it until it is past the cutoff too.
        Assert.Equal(0, await RemoveAndCommitAsync(connection, before: 50));
    }

    [Fact]
    public async Task Write_ThatChoseItsSequenceBeforeARemovedCheckpoint_IsStoredBeforeTheNewerOne()
    {
        var connection = await DatabaseAsync();

        Assert.Null(await WriteBesideOthersAsync(connection));

        Assert.Equal(["late", "third"], await RemainingAsync(connection));
    }

    // With a cutoff from before the late transaction read, the checkpoint that has its sequence is left.
    [Theory]
    [InlineData(IsolationLevel.ReadCommitted)]
    [InlineData(IsolationLevel.RepeatableRead)]
    public async Task Write_WithACutoffFromBeforeItsView_IsRefusedByTheUniqueIndex(
        IsolationLevel level
    )
    {
        var connection = await DatabaseAsync();

        var refused =
            level == IsolationLevel.ReadCommitted
                ? await WriteBesideOthersAsync(connection, before: 2)
                : await WriteFromAnOlderViewAsync(
                    connection,
                    database => database.Database.BeginTransactionAsync(level, Token),
                    before: 2
                );

        Assert.IsType<DbUpdateException>(refused);
        Assert.Equal(["second", "third"], await RemainingAsync(connection));
    }
}
