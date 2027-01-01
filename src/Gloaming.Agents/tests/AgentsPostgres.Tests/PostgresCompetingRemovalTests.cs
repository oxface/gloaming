using System.Data;
using Gloaming.Agents.Behaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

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
}
