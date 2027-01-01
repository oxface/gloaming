using System.Data;
using Gloaming.Agents.Behaviour;
using Gloaming.Samples.AgentPersistenceDemo;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Gloaming.Agents.Postgres.Tests;

public sealed class PostgresCompetingRemovalTests(PostgreSqlFixture postgres)
    : CompetingRemovalBehaviour(new PostgreSqlDatabase(postgres))
{
    // PostgreSQL's view is one of the whole transaction at these levels, and a removed entry no longer
    // refuses its sequence in the unique index. Without a head at the start, the late append can't see
    // the one that the others stored.
    [Theory]
    [InlineData(IsolationLevel.RepeatableRead, IsolationLevel.ReadCommitted, false, true)]
    [InlineData(IsolationLevel.RepeatableRead, IsolationLevel.ReadCommitted, true, true)]
    [InlineData(IsolationLevel.RepeatableRead, IsolationLevel.ReadCommitted, true, false)]
    [InlineData(IsolationLevel.Snapshot, IsolationLevel.ReadCommitted, false, true)]
    [InlineData(IsolationLevel.Snapshot, IsolationLevel.ReadCommitted, true, true)]
    [InlineData(IsolationLevel.Serializable, IsolationLevel.ReadCommitted, false, true)]
    [InlineData(IsolationLevel.Serializable, IsolationLevel.ReadCommitted, true, true)]
    [InlineData(IsolationLevel.Serializable, IsolationLevel.Serializable, false, true)]
    [InlineData(IsolationLevel.Serializable, IsolationLevel.Serializable, true, true)]
    public async Task Append_FromAnOlderViewOfTheConversation_IsRefused(
        IsolationLevel late,
        IsolationLevel others,
        bool removes,
        bool startsWithAHead
    ) =>
        Assert.IsAssignableFrom<DbUpdateException>(
            await RefuseAppendFromAnOlderViewAsync(
                database => database.Database.BeginTransactionAsync(late, Token),
                database => database.Database.BeginTransactionAsync(others, Token),
                removes,
                startsWithAHead
            )
        );

    // The changeover from hosts that don't map the heads, which leave the head as it was. A
    // transaction that read before their last append can take a removed number, also on a host that
    // maps the heads. So the README has every such transaction end before the first removal.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Changeover_WithATransactionFromBeforeTheLastUnmappedAppend_LetsItTakeARemovedNumber(
        bool startsWithAHead
    )
    {
        var connection = await StartedAsync(startsWithAHead);
        await using var late = OpenWithHeads(connection);
        await using var appending = await BeginOlderViewAsync(late);
        await AppendNextWithoutHeadsAsync(connection);
        await AppendNextWithoutHeadsAsync(connection);
        await RemoveAndCommitAsync(connection);

        Assert.Equal(2, await AppendAsync(late));
        await appending.CommitAsync(Token);

        long[] stored = [2, 3];
        Assert.Equal(stored, await SequencesAsync(connection));
    }

    // The same with the pause: the transaction begins after the last append without the heads.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Changeover_WithEveryTransactionFromAfterTheLastUnmappedAppend_RefusesAUsedNumber(
        bool startsWithAHead
    )
    {
        var connection = await StartedAsync(startsWithAHead);
        await AppendNextWithoutHeadsAsync(connection);
        await AppendNextWithoutHeadsAsync(connection);
        await using (var late = OpenWithHeads(connection))
        {
            await using var appending = await BeginOlderViewAsync(late);
            Assert.Equal(4, await AppendNextAsync(connection));
            Assert.Equal(5, await AppendNextAsync(connection));
            await RemoveAndCommitAsync(connection);

            await Assert.ThrowsAnyAsync<DbUpdateException>(() => AppendAsync(late));
        }

        long[] stored = [5];
        Assert.Equal(stored, await SequencesAsync(connection));
        Assert.Equal(6, await AppendNextAsync(connection));
    }

    private static async Task<IDbContextTransaction> BeginOlderViewAsync(DemoContext database)
    {
        var transaction = await database.Database.BeginTransactionAsync(
            IsolationLevel.RepeatableRead,
            Token
        );
        await Transcript(database).ReadAsync(cancellationToken: Token);
        return transaction;
    }
}
