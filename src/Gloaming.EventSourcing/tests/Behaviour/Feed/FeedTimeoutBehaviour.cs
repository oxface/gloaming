using System.Data.Common;
using Gloaming.EventSourcing.EntityFrameworkCore;
using static Gloaming.EventSourcing.FeedProof.FeedConsumer;

namespace Gloaming.EventSourcing.FeedBehaviour;

// The timeout of a feed's commands on the caller's plain connection. What an EF context's own
// timeout changes differs between the providers, and each database's suite has it.
public abstract class FeedTimeoutBehaviour(FeedHarness harness)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly FeedLimits Limits = new(32, 1024 * 1024);

    [Fact]
    public async Task FeedCommand_InATurnActivationOrRead_HasTheConnectionStringsCommandTimeout()
    {
        const int seconds = 77;
        string connection = await harness.CreateAsync();
        await harness.LedgerAsync(connection, 1, 10);
        await using var session = await harness.RecordAsync(connection, seconds);
        await using (var transaction = await session.Connection.BeginTransactionAsync(Token))
        {
            await AssertTimeoutsAsync(async () =>
                Assert.Equal(
                    ProjectionTurnStatus.Applied,
                    (
                        await harness.Feed.ProjectNextAsync(
                            transaction,
                            Ledger(),
                            new NoOutput(),
                            Limits,
                            Token
                        )
                    ).Status
                )
            );
            await AssertTimeoutsAsync(async () =>
                Assert.Equal(
                    ActivationStatus.Activated,
                    (
                        await harness.Feed.ActivateAsync(transaction, "ledger", "v1", null, Token)
                    ).Status
                )
            );
            await transaction.CommitAsync(Token);
        }

        await AssertTimeoutsAsync(() =>
            harness.Feed.ReadAsync(session.Connection, null, harness.Start, Limits, Token)
        );

        async Task AssertTimeoutsAsync(Func<Task> operation)
        {
            int before = session.Timeouts.Length;
            await operation();
            int[] own = session.Timeouts[before..];
            Assert.NotEmpty(own);
            Assert.All(own, timeout => Assert.Equal(seconds, timeout));
        }
    }

    private sealed class NoOutput : IProjection
    {
        public Task ApplyAsync(
            DbTransaction transaction,
            string generation,
            FeedPage page,
            CancellationToken cancellationToken
        ) => Task.CompletedTask;
    }
}
