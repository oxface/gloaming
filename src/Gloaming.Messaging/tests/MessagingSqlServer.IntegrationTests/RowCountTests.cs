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
    // the inbox's results count the statement alone. The outbox refuses an UPDATE trigger (below).
    [Fact]
    public async Task InboxResults_WithATriggerOnTheInboxTable_AreUnaffectedByItsRows()
    {
        await ExecuteAsync("CREATE TABLE billing.inbox_audit (step int)");
        await ExecuteAsync(
            """
            CREATE TRIGGER billing.inbox_audit_trigger ON billing.inbox
            AFTER INSERT, UPDATE, DELETE AS
            BEGIN
                INSERT INTO billing.inbox_audit (step) VALUES (1);
                INSERT INTO billing.inbox_audit (step) VALUES (2);
            END
            """
        );

        await AssertInboxRowCountsAsync(await Harness.OpenAsync());
        Assert.NotEqual(0, await CountAsync("billing.inbox_audit"));
    }

    // Documented limit: the claim returns the claimed row with OUTPUT, which SQL Server refuses
    // with error 334 on a table that has an enabled trigger for the statement. It fails before the
    // trigger runs, so a row that the trigger returns is never read as the claimed one.
    [Theory]
    [InlineData("AFTER")]
    [InlineData("INSTEAD OF")]
    public async Task OutboxClaim_WithAnUpdateTriggerOnItsTable_FailsWithSqlServerError334(
        string timing
    )
    {
        await ExecuteAsync(
            $"""
            CREATE TRIGGER billing.outbox_trigger
            ON billing.[outbox]]messages]
            {timing} UPDATE
            AS BEGIN SET NOCOUNT ON; SELECT 1; END
            """
        );
        await EnqueueAsync(Message());

        var error = await Assert.ThrowsAsync<SqlException>(async () =>
            await Harness
                .Dispatcher(new RecordingPublisher())
                .DispatchNextAsync(await Harness.OpenAsync(), Token)
        );
        Assert.Equal(334, error.Number);
    }

    // Every inbox result decided on a changed-row count, on one session: intake, failure
    // accounting, redrive, completion and retention.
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
            InboxProcessingResult.FailureRecorded,
            await InTransactionAsync(session, transaction =>
                processor.ProcessNextAsync(
                    transaction,
                    Subscription,
                    new RecordingHandler<Billing> { Failing = true },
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
            InboxProcessingResult.Processed,
            await InTransactionAsync(session, transaction =>
                processor.ProcessNextAsync(
                    transaction,
                    Subscription,
                    new RecordingHandler<Billing>(),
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
    }

    // Every outbox result decided on a changed-row count, on one session: failure accounting,
    // redrive, completion and retention.
    private async Task AssertOutboxRowCountsAsync(SqlConnection session)
    {
        var message = Message();
        await InTransactionAsync(session, async transaction =>
        {
            await Harness.Outbox.EnqueueAsync(transaction, message, Token);
            return true;
        });

        Assert.Equal(
            OutboxDispatchResult.FailureRecorded,
            await Harness
                .Dispatcher(
                    new RecordingPublisher { Failing = true },
                    new OutboxPolicy<Billing>("billing.refused")
                )
                .DispatchNextAsync(session, Token)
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
            OutboxDispatchResult.Published,
            await Harness.Dispatcher(new RecordingPublisher()).DispatchNextAsync(session, Token)
        );

        var cutoff = await Harness.CutoffAfterCompletedWorkAsync();
        Assert.Equal(
            1,
            await InTransactionAsync(session, transaction =>
                Harness.DeleteCompletedAsync(transaction, Route, cutoff)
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
