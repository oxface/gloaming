using System.Data;
using System.Data.Common;
using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.Data.SqlClient;

namespace Gloaming.Messaging.SqlServer.IntegrationTests;

// Results decided on how many rows a statement changed, where a session setting or a trigger
// changes the count SqlClient reports.
public sealed class RowCountTests(SqlServerFixture sqlServer) : SqlServerProof(sqlServer)
{
    // SET NOCOUNT ON, left on a pooled session or set by the server's user options, makes
    // ExecuteNonQuery report -1 rows. Every result decided on a changed-row count still holds.
    [Fact]
    public async Task InboxAndOutboxResults_OnASessionWithNoCountOn_AreUnchanged()
    {
        var session = await Harness.OpenAsync();
        await using (var noCount = session.CreateCommand())
        {
            noCount.CommandText = "SET NOCOUNT ON";
            await noCount.ExecuteNonQueryAsync(Token);
        }

        await AssertInboxRowCountsAsync(session);
        await AssertOutboxRowCountsAsync(session);
    }

    // A trigger's statements add to ExecuteNonQuery's count unless the trigger sets NOCOUNT ON;
    // the results count the statement alone.
    [Fact]
    public async Task InboxResults_WithATriggerOnTheInboxTable_AreUnaffectedByItsRows()
    {
        await CreateAuditTriggerAsync("billing.inbox");

        await AssertInboxRowCountsAsync(await Harness.OpenAsync());
        Assert.NotEqual(0, await CountAsync("billing.audit"));
    }

    [Fact]
    public async Task OutboxResults_WithATriggerOnTheOutboxTable_AreUnaffectedByItsRows()
    {
        await CreateAuditTriggerAsync("billing.[outbox]]messages]");

        await AssertOutboxRowCountsAsync(await Harness.OpenAsync());
        Assert.NotEqual(0, await CountAsync("billing.audit"));
    }

    // Two rows for each statement, on a table of its own.
    private async Task CreateAuditTriggerAsync(string table)
    {
        await ExecuteAsync("CREATE TABLE billing.audit (step int)");
        await ExecuteAsync(
            $"""
            CREATE TRIGGER billing.audit_trigger ON {table}
            AFTER INSERT, UPDATE, DELETE AS
            BEGIN
                INSERT INTO billing.audit (step) VALUES (1);
                INSERT INTO billing.audit (step) VALUES (2);
            END
            """
        );
    }

    // Every inbox result decided on a changed-row count, on one session: intake, failure
    // accounting, redrive, completion, retention and discard.
    private async Task AssertInboxRowCountsAsync(SqlConnection session)
    {
        var message = Incoming();
        var processor = Harness.Processor(new InboxPolicy<Billing>("billing.refused"));

        Assert.Equal(
            InboxReceiveResult.Queued,
            await InTransactionAsync(session, transaction =>
                Harness.Inbox.ReceiveAsync(transaction, Subscription, message, Token)
            )
        );
        Assert.Equal(
            new InboxProcessingResult(0, 1),
            await InTransactionAsync(session, transaction =>
                processor.ProcessAsync(
                    transaction,
                    Subscription,
                    new RecordingHandler<Billing> { Failing = true },
                    batchSize: 1,
                    Token
                )
            )
        );

        var receipt = await ScalarAsync<Guid>(
            "SELECT receipt_id FROM billing.inbox WHERE message_id = @id",
            message.MessageId
        );
        long revision = await ScalarAsync<long>(
            "SELECT revision FROM billing.inbox WHERE message_id = @id",
            message.MessageId
        );
        Assert.Equal(
            DeadLetterRedriveResult.Redriven,
            await InTransactionAsync(session, transaction =>
                Harness.InboxDeadLetters.RedriveAsync(
                    transaction,
                    Subscription,
                    message.ProducerKey,
                    message.MessageId,
                    receipt,
                    revision,
                    Token
                )
            )
        );
        Assert.Equal(
            new InboxProcessingResult(1, 0),
            await InTransactionAsync(session, transaction =>
                processor.ProcessAsync(
                    transaction,
                    Subscription,
                    new RecordingHandler<Billing>(),
                    batchSize: 1,
                    Token
                )
            )
        );

        var cutoff = await Harness.CutoffAfterCompletedWorkAsync();
        Assert.Equal(
            1,
            await InTransactionAsync(session, transaction =>
                Harness.DeleteProcessedAsync(transaction, Subscription, message.ProducerKey, cutoff)
            )
        );

        var unwanted = Incoming();
        await ReceiveAsync(unwanted);
        Assert.Equal(
            new InboxProcessingResult(0, 1),
            await InTransactionAsync(session, transaction =>
                processor.ProcessAsync(
                    transaction,
                    Subscription,
                    new RecordingHandler<Billing> { Failing = true },
                    batchSize: 1,
                    Token
                )
            )
        );
        receipt = await ScalarAsync<Guid>(
            "SELECT receipt_id FROM billing.inbox WHERE message_id = @id",
            unwanted.MessageId
        );
        Assert.Equal(
            DeadLetterDiscardResult.Discarded,
            await InTransactionAsync(session, transaction =>
                Harness.InboxDeadLetters.DiscardAsync(
                    transaction,
                    Subscription,
                    unwanted.ProducerKey,
                    unwanted.MessageId,
                    receipt,
                    expectedRevision: 1,
                    Token
                )
            )
        );
    }

    // Every outbox result decided on a changed-row count, on one session: failure accounting,
    // redrive, completion of one message and of several, retention and discard.
    private async Task AssertOutboxRowCountsAsync(SqlConnection session)
    {
        var message = Message();
        await InTransactionAsync(session, async transaction =>
        {
            await Harness.Outbox.EnqueueAsync(transaction, message, Token);
            return true;
        });

        Assert.Equal(
            new OutboxDispatchResult(0, 1, 0),
            await Harness
                .Dispatcher(
                    new RecordingPublisher { Failing = true },
                    new OutboxPolicy<Billing>("billing.refused")
                )
                .DispatchAsync(session, 1, Token)
        );

        long revision = await ScalarAsync<long>(
            "SELECT revision FROM billing.[outbox]]messages] WHERE message_id = @id",
            message.MessageId
        );
        Assert.Equal(
            DeadLetterRedriveResult.Redriven,
            await InTransactionAsync(session, transaction =>
                Harness.OutboxDeadLetters.RedriveAsync(
                    transaction,
                    Route,
                    message.MessageId,
                    revision,
                    Token
                )
            )
        );
        Assert.Equal(
            new OutboxDispatchResult(1, 0, 0),
            await Harness.Dispatcher(new RecordingPublisher()).DispatchAsync(session, 1, Token)
        );
        await EnqueueAsync(Message());
        await EnqueueAsync(Message());
        Assert.Equal(
            new OutboxDispatchResult(2, 0, 0),
            await Harness.Dispatcher(new RecordingPublisher()).DispatchAsync(session, 10, Token)
        );

        var cutoff = await Harness.CutoffAfterCompletedWorkAsync();
        Assert.Equal(
            3,
            await InTransactionAsync(session, transaction =>
                Harness.DeleteCompletedAsync(transaction, Route, cutoff)
            )
        );

        var unwanted = Message();
        await EnqueueAsync(unwanted);
        Assert.Equal(
            new OutboxDispatchResult(0, 1, 0),
            await Harness
                .Dispatcher(
                    new RecordingPublisher { Failing = true },
                    new OutboxPolicy<Billing>("billing.refused")
                )
                .DispatchAsync(session, 1, Token)
        );
        revision = await ScalarAsync<long>(
            "SELECT revision FROM billing.[outbox]]messages] WHERE message_id = @id",
            unwanted.MessageId
        );
        Assert.Equal(
            DeadLetterDiscardResult.Discarded,
            await InTransactionAsync(session, transaction =>
                Harness.OutboxDeadLetters.DiscardAsync(
                    transaction,
                    Route,
                    unwanted.MessageId,
                    revision,
                    Token
                )
            )
        );
    }

    private static async Task<T> InTransactionAsync<T>(
        SqlConnection session,
        Func<DbTransaction, Task<T>> operation
    )
    {
        await using var transaction = await session.BeginTransactionAsync(
            IsolationLevel.ReadCommitted,
            Token
        );
        var result = await operation(transaction);
        await transaction.CommitAsync(Token);
        return result;
    }
}
