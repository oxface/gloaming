using System.Text.Json;
using AgentPersistenceDemo;
using Gloaming.Agents.Workflows.EntityFrameworkCore;
using Gloaming.Conversations.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using DemoProgram = AgentPersistenceDemo.AdoptionJourney;

namespace Gloaming.Agents.Persistence.Tests;

public sealed partial class PersistenceTests
{
    [Fact]
    public async Task Checkpoints_OverlappingUnlockedAppends_RejectDuplicateSequence()
    {
        var connection = await DatabaseAsync();
        var winner = await CommitOneOfTwoAppendsAsync(connection, (database, text, token) =>
            new EfCheckpointStore<DemoContext>(
                database,
                "demo",
                "document",
                cancellationToken: token
            )
                .CreateCheckpointAsync("session", JsonSerializer.SerializeToElement(text))
                .AsTask()
        );

        await using var fresh = DemoContext.Open(connection);
        var store = new EfCheckpointStore<DemoContext>(
            fresh,
            "demo",
            "document",
            cancellationToken: Token
        );
        var retained = Assert.Single(await store.RetrieveIndexAsync("session"));
        Assert.Equal(winner.CheckpointId, retained.CheckpointId);
    }

    [Fact]
    public async Task Transcript_OverlappingUnlockedAppends_RejectDuplicateSequence()
    {
        var connection = await DatabaseAsync();
        var winner = await CommitOneOfTwoAppendsAsync(connection, (database, text, token) =>
            DemoProgram
                .Transcript(database)
                .AppendAsync(
                    Guid.NewGuid(),
                    "message",
                    1,
                    JsonSerializer.SerializeToElement(text),
                    DateTimeOffset.UtcNow,
                    token
                )
        );

        await using var fresh = DemoContext.Open(connection);
        var retained = Assert.Single(
            await DemoProgram.Transcript(fresh).ReadAsync(cancellationToken: Token)
        );
        Assert.Equal(winner.Id, retained.Id);
        Assert.Equal(1L, retained.Sequence);
    }

    [Fact]
    public async Task CollisionOptions_RunTheSaveGuardsBeforeTheRendezvous()
    {
        var connection = await DatabaseAsync();
        // The same options the collision proofs build, with a rendezvous that admits one save.
        var options = DemoContext.Options(connection, new AppendRendezvous(parties: 1));

        await using (var foreign = new DemoContext(options))
        {
            foreign.Add(
                new ConversationEntry
                {
                    PartitionKey = "foreign",
                    ConversationKey = "document",
                    Id = Guid.NewGuid(),
                    Sequence = 1,
                    Type = "message",
                    SchemaVersion = 1,
                    Payload = "{}",
                }
            );
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                foreign.SaveChangesAsync(Token)
            );
            Assert.Equal("The record belongs to another partition.", error.Message);
        }

        // Control: an ordinary append through the same options saves and reads back.
        await using var database = new DemoContext(options);
        await using (var transaction = await database.Database.BeginTransactionAsync(Token))
        {
            await DemoProgram
                .Transcript(database)
                .AppendAsync(
                    Guid.NewGuid(),
                    "message",
                    1,
                    JsonSerializer.SerializeToElement("kept"),
                    DateTimeOffset.UtcNow,
                    Token
                );
            await transaction.CommitAsync(Token);
        }

        await using var fresh = DemoContext.Open(connection);
        var retained = Assert.Single(
            await DemoProgram.Transcript(fresh).ReadAsync(cancellationToken: Token)
        );
        Assert.Equal("\"kept\"", retained.Payload);
    }

    private static async Task<TResult> CommitOneOfTwoAppendsAsync<TResult>(
        string connection,
        Func<DemoContext, string, CancellationToken, Task<TResult>> append
    )
    {
        var rendezvous = new AppendRendezvous();
        // The runtime options, so both appends pass the save guards before they meet.
        var options = DemoContext.Options(connection, rendezvous);
        await using var first = new DemoContext(options);
        await using var second = new DemoContext(options);
        await using var firstTransaction = await first.Database.BeginTransactionAsync(Token);
        await using var secondTransaction = await second.Database.BeginTransactionAsync(Token);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        var firstAppend = append(first, "first", deadline.Token);
        var secondAppend = append(second, "second", deadline.Token);
        try
        {
            var winner = await Task.WhenAny(firstAppend, secondAppend);
            var retained = await winner;
            Assert.True(
                rendezvous.BothReady,
                "Both appends must reach save before either commits."
            );

            var firstWon = winner == firstAppend;
            var winnerTransaction = firstWon ? firstTransaction : secondTransaction;
            var loserTransaction = firstWon ? secondTransaction : firstTransaction;
            var loser = firstWon ? secondAppend : firstAppend;
            await winnerTransaction.CommitAsync(deadline.Token);

            var error = await Assert.ThrowsAsync<DbUpdateException>(() => loser);
            var postgres = Assert.IsType<PostgresException>(error.InnerException);
            Assert.Equal(PostgresErrorCodes.UniqueViolation, postgres.SqlState);
            await loserTransaction.RollbackAsync(deadline.Token);
            return retained;
        }
        finally
        {
            await deadline.CancelAsync();
            // Drain both appends before disposing their transactions, even if an assertion failed.
            await ((Task)Task.WhenAll(firstAppend, secondAppend)).ConfigureAwait(
                ConfigureAwaitOptions.SuppressThrowing
            );
        }
    }

    private sealed class AppendRendezvous(int parties = 2) : SaveChangesInterceptor
    {
        private readonly TaskCompletionSource ready = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        private int arrivals;

        public bool BothReady => ready.Task.IsCompletedSuccessfully;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            // Each store has chosen its sequence from the same committed state; neither has inserted yet.
            if (Interlocked.Increment(ref arrivals) == parties)
                ready.SetResult();

            await ready.Task.WaitAsync(cancellationToken);
            return result;
        }
    }
}
