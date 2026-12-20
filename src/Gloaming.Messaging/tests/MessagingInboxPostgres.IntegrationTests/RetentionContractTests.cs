using System.Data.Common;
using System.Transactions;
using Gloaming.Messaging.Postgres;
using Gloaming.Messaging.TestSupport;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using static Gloaming.Messaging.InboxPostgres.IntegrationTests.InboxProof;
using IsolationLevel = System.Data.IsolationLevel;

namespace Gloaming.Messaging.InboxPostgres.IntegrationTests;

public sealed partial class RetentionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeduplicationAndContentEvidenceExpireOnlyOnDeletionAndOldDeliveryExecutesAgain(
        bool changedEnvelope
    )
    {
        string connection = await DatabaseAsync(postgres);
        Guid counter = Guid.NewGuid();
        await using (var setup = Context(connection))
        {
            setup.Add(
                new SharedState
                {
                    Id = counter,
                    Value = 0,
                    Version = 1,
                }
            );
            await setup.SaveChangesAsync(Token);
        }

        await using var provider = Provider(
            connection,
            new HandlerScenario
            {
                OnHandle = async (database, _, token) =>
                {
                    var state = await database
                        .Set<SharedState>()
                        .SingleAsync(row => row.Id == counter, token);
                    state.Value++;
                },
            }
        );
        var original = Message();
        var changed = Message(original.MessageId, "{\"value\":2}");
        Assert.Equal(InboxReceiveResult.Queued, await ReceiveAsync(provider, original));
        Assert.Equal(InboxProcessingResult.Processed, await ProcessAsync(provider));
        await using var read = Context(connection);
        var retained = await read.Set<InboxRow>().AsNoTracking().SingleAsync(Token);
        Assert.Equal(InboxReceiveResult.AlreadyReceived, await ReceiveAsync(provider, original));
        await Assert.ThrowsAsync<InboxMessageConflictException>(() =>
            ReceiveAsync(provider, changed)
        );
        await SqlAsync(connection, "UPDATE receiver.inbox SET processed_at = '2020-01-01Z'");
        Assert.Equal(InboxReceiveResult.AlreadyReceived, await ReceiveAsync(provider, original));
        await Assert.ThrowsAsync<InboxMessageConflictException>(() =>
            ReceiveAsync(provider, changed)
        );
        Assert.Equal(
            0,
            await read.DeleteProcessedAsync("render", "exports", Cutoff.AddDays(-2), 1, Token)
        );
        Assert.Equal(1, await read.DeleteProcessedAsync("render", "exports", Cutoff, 1, Token));
        Assert.Equal(0, await read.DeleteProcessedAsync("render", "exports", Cutoff, 1, Token));
        Assert.Equal(
            InboxReceiveResult.Queued,
            await ReceiveAsync(provider, changedEnvelope ? changed : original)
        );
        var recreated = await read.Set<InboxRow>().AsNoTracking().SingleAsync(Token);
        Assert.NotEqual(retained.ReceiptId, recreated.ReceiptId);
        Assert.True(recreated.ReceivedAt >= retained.ReceivedAt);
        Assert.Equal(0, recreated.Revision);
        Assert.Equal(0, recreated.FailureCount);
        Assert.Equal(0, recreated.RedriveCount);
        Assert.Equal(InboxProcessingResult.Processed, await ProcessAsync(provider));
        Assert.Equal(InboxProcessingResult.NoWork, await ProcessAsync(provider));
        Assert.Equal(2, (await read.Set<SharedState>().AsNoTracking().SingleAsync(Token)).Value);
    }

    [Fact]
    public async Task EqualProcessedTimesUseDatabaseUuidOrderAndRepeatedBatchesStayBounded()
    {
        string connection = await DatabaseAsync(postgres);
        await using var provider = Provider(connection);
        Guid[] ids =
        [
            Guid.Parse("00000000-0000-0000-0000-000000000001"),
            Guid.Parse("00000000-0000-0000-0000-000000000002"),
            Guid.Parse("ffffffff-0000-0000-0000-000000000001"),
        ];
        foreach (Guid id in ids.Reverse())
            await ReceiveAsync(provider, Message(id));

        await SqlAsync(connection, "UPDATE receiver.inbox SET processed_at = '2020-01-01Z'");
        await using var database = Context(connection);
        Assert.Equal(
            2,
            await database.DeleteProcessedAsync(
                "render",
                "exports",
                Cutoff.ToOffset(TimeSpan.FromHours(3)),
                2,
                Token
            )
        );
        Assert.Equal(
            ids[2],
            (await database.Set<InboxRow>().AsNoTracking().SingleAsync(Token)).MessageId
        );
        Assert.Equal(1, await database.DeleteProcessedAsync("render", "exports", Cutoff, 2, Token));
        Assert.Equal(0, await database.DeleteProcessedAsync("render", "exports", Cutoff, 2, Token));
    }

    // The batch rule itself is StorageRulesTests.RetentionBatchesHoldOneThroughOneThousandRows.
    [Fact]
    public async Task InvalidBatchRejectsWithoutOpeningStorage() =>
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            PostgresInboxRetention.DeleteProcessedBatchAsync(
                new UntouchableTransaction(),
                Inbox,
                "render",
                "exports",
                Cutoff,
                1001,
                Token
            )
        );

    [Fact]
    public async Task CleanupRejectsFutureCutoffBlankLanesNonReadCommittedOrAmbientTransactionsAndCancellation()
    {
        string connection = await DatabaseAsync(postgres);
        await using var database = new NpgsqlConnection(connection);
        await database.OpenAsync(Token);

        async Task<int> CleanupAsync(
            DbTransaction transaction,
            string subscription = "render",
            string producer = "exports",
            DateTimeOffset? cutoff = null,
            CancellationToken? token = null
        ) =>
            await PostgresInboxRetention.DeleteProcessedBatchAsync(
                transaction,
                Inbox,
                subscription,
                producer,
                cutoff ?? Cutoff,
                1,
                token ?? Token
            );

        await using (
            var transaction = await database.BeginTransactionAsync(
                IsolationLevel.ReadCommitted,
                Token
            )
        )
        {
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
                CleanupAsync(transaction, cutoff: DateTimeOffset.MaxValue)
            );
            await Assert.ThrowsAnyAsync<ArgumentException>(() =>
                CleanupAsync(transaction, subscription: " ")
            );
            await Assert.ThrowsAnyAsync<ArgumentException>(() =>
                CleanupAsync(transaction, producer: "")
            );

            using (var ambient = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    CleanupAsync(transaction)
                );

            using var cancelled = new CancellationTokenSource();
            await cancelled.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                CleanupAsync(transaction, token: cancelled.Token)
            );
        }

        await using (
            var repeatable = await database.BeginTransactionAsync(
                IsolationLevel.RepeatableRead,
                Token
            )
        )
            await Assert.ThrowsAsync<InvalidOperationException>(() => CleanupAsync(repeatable));
    }
}
