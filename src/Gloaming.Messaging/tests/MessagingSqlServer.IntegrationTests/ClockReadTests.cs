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
        var dueIntentTable = new StorageTable("billing", "clock_due_intents_" + run);
        var generationTable = new StorageTable("billing", "clock_generations_" + run);
        await ExecuteAsync(SqlServerMessagingSchema.CreateDueIntentTableSql(dueIntentTable));
        await ExecuteAsync(SqlServerMessagingSchema.CreateRecurringIntentTableSql(generationTable));
        var setTable = new StorageTable("billing", "clock_sets_" + run);
        var contributionTable = new StorageTable("billing", "clock_contributions_" + run);
        await ExecuteAsync(
            SqlServerMessagingSchema.CreateContributionTablesSql(setTable, contributionTable)
        );
        await ExecuteAsync(SqlServerMessagingSchema.CreateOutboxTableSql(outboxTable));
        await ExecuteAsync(SqlServerMessagingSchema.CreateInboxTableSql(inboxTable));

        await UseOutboxAsync(outboxTable);
        await UseInboxAsync(inboxTable);
        await UseDueIntentsAsync(dueIntentTable, outboxTable);
        await UseRecurrenceAsync(
            generationTable,
            new SqlServerDueIntents<Billing>(dueIntentTable, outboxTable)
        );
        await UseContributionsAsync(
            new SqlServerContributionSets<Billing>(
                setTable,
                contributionTable,
                new SqlServerOutbox<Billing>(outboxTable),
                new SqlServerDueIntents<Billing>(dueIntentTable, outboxTable)
            )
        );

        var commands = await ClockCommandsAsync(run);

        // Outbox: claim, completion, retry, dead letter, redrive and backlog. Inbox: lock, completion,
        // retry, dead letter, redrive and backlog. Due intents: release, suppression by key and by
        // schedule, and backlog. Recurrence: the update of a generation. Contributions: that of a set.
        Assert.Equal(18, commands.Count);
        Assert.All(commands, text => Assert.Single(Regex.Matches(text, "SYSDATETIMEOFFSET")));
    }

    private async Task UseOutboxAsync(StorageTable table)
    {
        var outbox = new SqlServerOutbox<Billing>(table);
        var messages = new[] { Message(), Message(), Message() };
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
        await dispatcher.DispatchAsync(await Harness.OpenAsync(), 1, Token);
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
        await SqlServerInboxDiagnostics.ReadBacklogAsync(redrive.Transaction, table, Token);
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
        await processor.ProcessAsync(step.Transaction, Subscription, handler, batchSize: 1, Token);
        await step.CommitAsync();
        return handler.MessageId;
    }

    private async Task UseDueIntentsAsync(StorageTable table, StorageTable outbox)
    {
        var intents = new SqlServerDueIntents<Billing>(table, outbox);
        var due = new DateTimeOffset(2030, 3, 15, 9, 0, 0, TimeSpan.Zero);
        var keys = Enumerable
            .Range(0, 3)
            .Select(_ => new DueIntentKey("billing", Guid.NewGuid(), Guid.NewGuid()))
            .ToArray();
        await using var transaction = await Harness.BeginAsync();
        foreach (var key in keys)
            await intents.StageAsync(transaction.Transaction, key, due, Message(), Token);

        Assert.Equal(
            DueIntentSuppression.Suppressed,
            await intents.SuppressAsync(transaction.Transaction, keys[0], Token)
        );
        Assert.Equal(
            new(1, false),
            await intents.SuppressPendingAsync(
                transaction.Transaction,
                "billing",
                keys[1].ScheduleId,
                1,
                Token
            )
        );
        Assert.Single(
            await intents.ReleaseAsync(transaction.Transaction, "billing", due, 10, Token)
        );
        await SqlServerDueIntentDiagnostics.ReadBacklogAsync(transaction.Transaction, table, Token);
        await transaction.CommitAsync();
    }

    private async Task UseRecurrenceAsync(StorageTable table, IDueIntents<Billing> dueIntents)
    {
        var recurrence = new SqlServerRecurringIntents<Billing>(table, dueIntents);
        var key = new RecurringIntentKey("billing", Guid.NewGuid(), Guid.NewGuid());
        var calendar = new IntervalRecurrenceCalendar(
            "hourly-v1",
            new(2030, 3, 15, 9, 0, 0, TimeSpan.Zero),
            TimeSpan.FromHours(1)
        );
        await using var transaction = await Harness.BeginAsync();
        await recurrence.RegisterAsync(
            transaction.Transaction,
            key,
            calendar,
            MissedOccurrences.Skip,
            Token
        );
        Assert.Equal(
            new(0, false),
            await recurrence.StopAsync(transaction.Transaction, key, 1, Token)
        );
        await transaction.CommitAsync();
    }

    private async Task UseContributionsAsync(SqlServerContributionSets<Billing> sets)
    {
        var key = new ContributionSetKey("billing", Guid.NewGuid(), Guid.NewGuid());
        await using var transaction = await Harness.BeginAsync();
        await sets.RegisterAsync(
            transaction.Transaction,
            key,
            new(["ana"], 1, Message(), null),
            Token
        );
        Assert.Equal(
            ContributionResult.Completed,
            await sets.AddAsync(
                transaction.Transaction,
                key,
                "ana",
                new("billing.answer", 1, Message().Payload),
                Token
            )
        );
        await transaction.CommitAsync();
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
