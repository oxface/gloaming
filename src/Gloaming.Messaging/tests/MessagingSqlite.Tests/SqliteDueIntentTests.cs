using System.Data.Common;
using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Messaging.TestSupport;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Messaging.Sqlite.Tests;

public sealed class SqliteDueIntentTests : DueIntentBehaviour<BillingStore>
{
    // Every row gets one queue time, because this connection's clock stands still. The IDs descend,
    // so an order by ID is the reverse of the order the rows were written in, which dispatch must
    // keep: for messages enqueued one by one and for releases, whose occurrences were staged latest
    // first.
    [Fact]
    public async Task OutboxRows_QueuedInOneMillisecond_AreDispatchedInTheOrderTheyWereWritten()
    {
        await using var harness = await HarnessAsync();
        var messages = Enumerable
            .Range(0, 10)
            .Select(index => new OutgoingMessage(
                new Guid(0xFF - index, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0),
                "billing.route",
                "billing.reminder",
                1,
                Json("{}")
            ))
            .ToArray();
        var connection = (SqliteConnection)await harness.Storage.DispatchConnectionAsync();
        connection.CreateFunction("julianday", (string _) => 2460000.5, isDeterministic: true);

        await WriteAsync(tx => harness.Storage.Outbox.EnqueueAsync(tx, messages[0], Token));
        await WriteAsync(tx => harness.Storage.Outbox.EnqueueAsync(tx, messages[1], Token));
        for (int index = 8; index >= 2; index--)
            await WriteAsync(tx =>
                harness
                    .DueIntents()
                    .StageAsync(tx, Occurrence(), Due.AddMinutes(index), messages[index], Token)
            );
        foreach (int first in (int[])[2, 5, 8])
            await WriteAsync(async tx =>
                Assert.Equal(
                    messages[first..Math.Min(first + 3, 9)].Select(message => message.MessageId),
                    await harness.DueIntents().ReleaseAsync(tx, Scope, Due.AddDays(1), 3, Token)
                )
            );
        await WriteAsync(tx => harness.Storage.Outbox.EnqueueAsync(tx, messages[9], Token));

        Assert.Equal(
            1L,
            await harness.CountAsync(
                $"(SELECT DISTINCT available_at, queued_at FROM {harness.Storage.OutboxTable})"
            )
        );
        Assert.Equal(
            messages.Select(message => message.MessageId),
            (await DispatchAsync(harness)).Select(message => message.MessageId)
        );

        async Task WriteAsync(Func<DbTransaction, Task> write)
        {
            await using var transaction = connection.BeginTransaction(deferred: true);
            await write(transaction);
            await transaction.CommitAsync(Token);
        }
    }

    // The driver ignores the token while it waits for the write lock, so a cancellation can arrive
    // when the envelopes are already copied. A trigger cancels at exactly that moment. The release
    // must then also mark the occurrences: a caller who commits would publish them twice.
    [Fact]
    public async Task Release_CancelledWhileItCopiesEnvelopes_StillMarksTheirOccurrencesReleased()
    {
        await using var harness = await HarnessAsync();
        await StageAsync(harness, Occurrence(), Due);
        await StageAsync(harness, Occurrence(), Due);
        var connection = (SqliteConnection)await harness.Storage.DispatchConnectionAsync();
        using var cancellation = new CancellationTokenSource();
        connection.CreateFunction("cancel_release", () =>
        {
            cancellation.Cancel();
            return 0;
        });
        await harness.ExecuteAsync(
            "CREATE TRIGGER cancelling AFTER INSERT ON \"billing\"\"outbox\" BEGIN SELECT cancel_release(); END"
        );

        await using (var transaction = connection.BeginTransaction(deferred: true))
        {
            var released = await harness
                .DueIntents()
                .ReleaseAsync(transaction, Scope, Due, 10, cancellation.Token);
            Assert.Equal(2, released.Count);
            await transaction.CommitAsync(Token);
        }

        Assert.True(cancellation.IsCancellationRequested);
        Assert.Equal(2L, await OutboxAsync(harness));
        Assert.Equal(2L, await IntentsAsync(harness, DueIntentState.Released));
    }

    [Fact]
    public Task ClosedIntentRetention_WithAnInvalidScopeOrBatchSize_IsRejectedBeforeUsingTheTransaction() =>
        ClosedIntentRetention.RefusesInvalidArgumentsAsync(
            (scope, batchSize) =>
                SqliteDueIntentRetention.DeleteClosedBatchAsync(
                    new UntouchableTransaction(),
                    SqliteScheduling.DueIntents,
                    scope,
                    Due,
                    batchSize,
                    Token
                )
        );

    [Fact]
    public void Registration_OfDueIntentsAndContributionSets_ResolvesBothForTheirStore()
    {
        using var provider = new ServiceCollection()
            .AddSqliteOutbox<BillingStore>(SqliteBilling.Outbox)
            .AddSqliteDueIntents<BillingStore>(SqliteScheduling.DueIntents, SqliteBilling.Outbox)
            .AddSqliteContributionSets<BillingStore>(
                SqliteScheduling.Sets,
                SqliteScheduling.Contributions
            )
            .BuildServiceProvider(
                new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
            );
        using var scope = provider.CreateScope();

        Assert.IsType<SqliteDueIntents<BillingStore>>(
            scope.ServiceProvider.GetRequiredService<IDueIntents<BillingStore>>()
        );
        Assert.IsType<SqliteContributionSets<BillingStore>>(
            scope.ServiceProvider.GetRequiredService<IContributionSets<BillingStore>>()
        );
    }

    protected override Task<SchedulingHarness<BillingStore>> HarnessAsync() =>
        SqliteScheduling.CreateAsync<BillingStore>();
}
