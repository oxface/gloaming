using System.Data.Common;
using Gloaming.Messaging.WorkflowBehaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Gloaming.Messaging.Sqlite.Tests;

public sealed class SqliteWorkflowCompetitionTests(SqliteFixture sqlite)
    : WorkflowCompetitionBehaviour(new SqliteWorkflowHarness(sqlite))
{
    // A deferred transaction holds no lock when it begins, so the turn itself takes the write lock,
    // before it reads the row. Reading first would run the method on a row another turn is
    // changing.
    [Fact]
    public async Task Turn_InADeferredTransactionBesideAnOpenTurn_FailsBeforeItsMethodRuns()
    {
        var connection = await Database();
        var methods = new WorkspaceMethods();
        var first = await Start(connection, methods, new(Guid.NewGuid()));
        await using var open = Context(connection);
        await using var tx = await open.Database.BeginTransactionAsync(Token);
        await Runner(methods)
            .HandleReplyAsync(tx.GetDbTransaction(), first.Key, Reply(first, true), Token);
        await using var competitor = new SqliteConnection(Provider.WithWriterWait(connection, 1));
        await competitor.OpenAsync(Token);
        await using var deferred = competitor.BeginTransaction(deferred: true);
        var excluded = await Assert.ThrowsAnyAsync<DbException>(() =>
            Runner(methods).HandleReplyAsync(deferred, first.Key, Reply(first, true), Token)
        );
        Assert.True(Provider.IsWriterExcluded(excluded), excluded.ToString());
        Assert.Equal(1, methods.Invocations.Count(name => name == "created"));
    }
}
