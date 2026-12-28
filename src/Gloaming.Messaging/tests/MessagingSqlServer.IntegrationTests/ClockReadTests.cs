using System.Text.RegularExpressions;
using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.Data.SqlClient;

namespace Gloaming.Messaging.SqlServer.IntegrationTests;

// SQL Server reads its clock once for each reference, not once for each statement, and two reads
// can be some milliseconds apart. Stored times show that only by chance, and a claim's eligibility
// time is not stored, so this proof reads the text of the commands SQL Server ran.
public sealed class ClockReadTests(SqlServerFixture sqlServer) : SqlServerProof(sqlServer)
{
    [Fact]
    public async Task Commands_OfEveryOperationThatUsesTheClock_ReadItOnce()
    {
        // The plan cache is instance-wide, so tables of this test's own find its commands.
        string run = Guid.NewGuid().ToString("N");
        var outboxTable = new StorageTable("billing", "clock_outbox_" + run);
        var inboxTable = new StorageTable("billing", "clock_inbox_" + run);
        await ExecuteAsync(SqlServerMessagingSchema.CreateOutboxTableSql(outboxTable));
        await ExecuteAsync(SqlServerMessagingSchema.CreateInboxTableSql(inboxTable));

        await UseOutboxAsync(outboxTable);
        await UseInboxAsync(inboxTable);

        var commands = await ClockCommandsAsync(run);

        // Outbox: claim, completion, retry, dead letter, redrive, backlog, and the claim and the
        // completion of a batch. Inbox: lock, completion, retry, dead letter and redrive.
        Assert.Equal(13, commands.Count);
        Assert.All(commands, text => Assert.Single(Regex.Matches(text, "SYSDATETIMEOFFSET")));
    }

    private async Task UseOutboxAsync(StorageTable table)
    {
        var outbox = new SqlServerOutbox<Billing>(table);
        var messages = new[] { Message(), Message(), Message(), Message() };
        await using (var transaction = await Harness.BeginAsync())
        {
            foreach (var message in messages)
                await outbox.EnqueueAsync(transaction.Transaction, message, Token);
            await transaction.CommitAsync();
        }

        await DispatchAsync(table, fails: false, null);
        await DispatchAsync(
            table,
            fails: true,
            new FailureDecision.RetryAfter(TimeSpan.FromHours(1), "billing.later")
        );
        Guid stopped = await DispatchAsync(
            table,
            fails: true,
            new FailureDecision.DeadLetter("billing.stopped")
        );
        Assert.Equal(
            new OutboxBatchResult(1, 0, 0),
            await new SqlServerOutboxDispatcher<Billing>(
                table,
                new RecordingPublisher(),
                new() { LeaseDuration = TimeSpan.FromSeconds(30), RetryDelay = TimeSpan.Zero }
            ).DispatchBatchAsync(await Harness.OpenAsync(), 10, Token)
        );

        await using var redrive = await Harness.BeginAsync();
        var letters = new SqlServerOutboxDeadLetters<Billing>(table);
        var letter = await letters.GetAsync(redrive.Transaction, Route, stopped, Token);
        Assert.NotNull(letter);
        Assert.Equal(
            DeadLetterRedriveResult.Redriven,
            await letters.RedriveAsync(redrive.Transaction, Route, stopped, letter.Revision, Token)
        );
        await SqlServerOutboxDiagnostics.ReadBacklogAsync(redrive.Transaction, table, Route, Token);
        await redrive.CommitAsync();
    }

    // Claims the next message, records its outcome and returns its ID.
    private async Task<Guid> DispatchAsync(
        StorageTable table,
        bool fails,
        FailureDecision? decision
    )
    {
        Guid claimed = Guid.Empty;
        var publisher = new RecordingPublisher
        {
            Failing = fails,
            OnPublish = (message, _) =>
            {
                claimed = message.MessageId;
                return Task.CompletedTask;
            },
        };
        var dispatcher = new SqlServerOutboxDispatcher<Billing>(
            table,
            publisher,
            new() { LeaseDuration = TimeSpan.FromSeconds(30), RetryDelay = TimeSpan.Zero },
            decision is null ? null : new OutboxPolicy<Billing>(_ => decision)
        );
        await dispatcher.DispatchNextAsync(await Harness.OpenAsync(), Token);
        return claimed;
    }

    private async Task UseInboxAsync(StorageTable table)
    {
        var inbox = new SqlServerInbox<Billing>(table);
        var messages = new[] { Incoming(), Incoming(), Incoming() };
        await using (var transaction = await Harness.BeginAsync())
        {
            foreach (var message in messages)
                await inbox.ReceiveAsync(transaction.Transaction, Subscription, message, Token);
            await transaction.CommitAsync();
        }

        await ProcessAsync(table, fails: false, null);
        await ProcessAsync(
            table,
            fails: true,
            new FailureDecision.RetryAfter(TimeSpan.FromHours(1), "billing.later")
        );
        Guid stopped = await ProcessAsync(
            table,
            fails: true,
            new FailureDecision.DeadLetter("billing.stopped")
        );

        await using var redrive = await Harness.BeginAsync();
        var letters = new SqlServerInboxDeadLetters<Billing>(table);
        var letter = await letters.GetAsync(
            redrive.Transaction,
            Subscription,
            "orders",
            stopped,
            Token
        );
        Assert.NotNull(letter);
        Assert.Equal(
            DeadLetterRedriveResult.Redriven,
            await letters.RedriveAsync(
                redrive.Transaction,
                Subscription,
                "orders",
                stopped,
                letter.ReceiptId,
                letter.Revision,
                Token
            )
        );
        await redrive.CommitAsync();
    }

    // Processes the next delivery in one committed step and returns its message ID.
    private async Task<Guid> ProcessAsync(StorageTable table, bool fails, FailureDecision? decision)
    {
        var processor = new SqlServerInboxProcessor<Billing>(
            table,
            TimeSpan.Zero,
            decision is null ? null : new InboxPolicy<Billing>(_ => decision)
        );
        var handler = new LastDelivery(fails);
        await using var step = await Harness.BeginAsync();
        await processor.ProcessNextAsync(step.Transaction, Subscription, handler, Token);
        await step.CommitAsync();
        return handler.MessageId;
    }

    // The cached text of each command that names one of this test's tables and reads the clock.
    private async Task<IReadOnlyList<string>> ClockCommandsAsync(string run)
    {
        await using var command = Harness.Reads.CreateCommand();
        command.CommandText = """
            SELECT DISTINCT statement.text
            FROM sys.dm_exec_query_stats AS stats
            CROSS APPLY sys.dm_exec_sql_text(stats.sql_handle) AS statement
            WHERE CHARINDEX(@run, statement.text) > 0
                AND CHARINDEX(N'SYSDATETIMEOFFSET', statement.text) > 0
            """;
        command.Parameters.Add(new SqlParameter("run", run));
        List<string> texts = [];
        await using var reader = await command.ExecuteReaderAsync(Token);
        while (await reader.ReadAsync(Token))
            texts.Add(reader.GetString(0));

        return texts;
    }

    private sealed class LastDelivery(bool fails) : IInboxHandler<Billing>
    {
        public Guid MessageId { get; private set; }

        public Task HandleAsync(InboxDelivery delivery, CancellationToken cancellationToken)
        {
            MessageId = delivery.Message.MessageId;
            return fails
                ? throw new InvalidOperationException("The invoice could not be issued.")
                : Task.CompletedTask;
        }
    }
}
