using Gloaming.Messaging.Workflows.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Messaging.WorkflowBehaviour;

public abstract partial class WorkflowBehaviour
{
    [Fact]
    public async Task ProcessingStep_WithAReply_CommitsTheTurnTheNextRequestAndTheCompletion()
    {
        var connection = await Database();
        var methods = new WorkspaceMethods();
        var first = await Start(connection, methods, new(Guid.NewGuid()));
        await using var provider = Services(connection, methods);
        var reply = Reply(first, true);
        await Receive(provider, reply);
        Assert.Equal(InboxProcessingResult.Processed, await Process(provider));
        await using var db = Context(connection);
        var row = await db.Set<WorkflowInstanceRecord>().SingleAsync(Token);
        Assert.Equal(2, row.Version);
        Assert.Equal(
            1,
            await Outgoing(
                db,
                $"{MessageId(row.PendingCommandId)} AND message_name = 'resource.activate' AND causation_id = '{reply.MessageId:D}'"
            )
        );
        Assert.Equal(1, await Incoming(db, "processed_at IS NOT NULL"));
    }

    [Fact]
    public async Task ProcessingStep_WhenTheDatabaseRejectsTheNextRequest_RollsBackTheTurnAndRecoversLater()
    {
        var connection = await Database();
        var methods = new WorkspaceMethods();
        var first = await Start(connection, methods, new(Guid.NewGuid()));
        await using var provider = Services(connection, methods);
        await Receive(provider, Reply(first, true));
        var (schema, table) = (Outbox.Schema, Outbox.Name);
        await using (var db = Context(connection))
            await db.Database.ExecuteSqlRawAsync(
                Provider.AddCheckSql(schema, table, "reject_activation", row =>
                    $"{row}message_name <> 'resource.activate'"
                ),
                Token
            );

        Assert.Equal(InboxProcessingResult.FailureRecorded, await Process(provider));
        await using (var observer = Context(connection))
        {
            Assert.Equal(first, await Runner(observer, methods).ReadAsync(first.Key, Token));
            Assert.Equal(1, await Outgoing(observer));
            Assert.Equal(1, await Incoming(observer, "processed_at IS NULL"));
            await observer.Database.ExecuteSqlRawAsync(
                Provider.DropCheckSql(schema, table, "reject_activation"),
                Token
            );
        }

        Assert.Equal(InboxProcessingResult.Processed, await Process(provider));
        await using var recovered = Context(connection);
        Assert.Equal(2, (await recovered.Set<WorkflowInstanceRecord>().SingleAsync(Token)).Version);
        Assert.Equal(2, await Outgoing(recovered));
        Assert.Equal(1, await Incoming(recovered, "processed_at IS NOT NULL"));
    }

    [Fact]
    public async Task Delivery_CarryingAnAlreadyRetainedOutcome_IsProcessedWithoutRunningTheContinuationAgain()
    {
        var connection = await Database();
        var methods = new WorkspaceMethods();
        var first = await Start(connection, methods, new(Guid.NewGuid()));
        await using var provider = Services(connection, methods);
        await Receive(provider, Reply(first, true));
        Assert.Equal(InboxProcessingResult.Processed, await Process(provider));
        await Receive(provider, Reply(first, true));
        Assert.Equal(InboxProcessingResult.Processed, await Process(provider));
        Assert.Equal(1, methods.Invocations.Count(name => name == "created"));
        await using var observer = Context(connection);
        Assert.Equal(2, await Incoming(observer, "processed_at IS NOT NULL"));
        Assert.Equal(2, await Outgoing(observer));
        Assert.Equal(2, (await observer.Set<WorkflowInstanceRecord>().SingleAsync(Token)).Version);
    }
}
