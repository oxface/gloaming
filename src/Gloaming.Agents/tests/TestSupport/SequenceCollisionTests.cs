using System.Data.Common;
using System.Text.Json;
using AgentPersistenceDemo;
using Gloaming.Agents.Workflows.EntityFrameworkCore;
using Gloaming.Conversations.EntityFrameworkCore;
using Microsoft.Agents.AI.Workflows;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using DemoProgram = AgentPersistenceDemo.AdoptionJourney;

namespace Gloaming.Agents.TestSupport;

public abstract partial class PersistenceTests
{
    [Fact]
    public async Task Checkpoints_OverlappingUnlockedAppends_RejectDuplicateSequence()
    {
        var connection = await DatabaseAsync();
        Func<DemoContext, string, CancellationToken, Task<CheckpointInfo>> append = (
            database,
            text,
            token
        ) =>
            new EfCheckpointStore<DemoContext>(
                database,
                "demo",
                "document",
                cancellationToken: token
            )
                .CreateCheckpointAsync("session", JsonSerializer.SerializeToElement(text))
                .AsTask();
        if (provider.SingleWriter)
        {
            var (first, second) = await AppendOneAfterTheOtherAsync(
                connection,
                append,
                sequence => new AgentCheckpoint
                {
                    PartitionKey = "demo",
                    ConversationKey = "document",
                    SessionId = "session",
                    CheckpointId = "duplicate",
                    Sequence = sequence,
                    Payload = "{}",
                }
            );
            await using var serialized = Open(connection);
            Assert.Equal(
                new[] { first.CheckpointId, second.CheckpointId },
                (
                    await new EfCheckpointStore<DemoContext>(
                        serialized,
                        "demo",
                        "document",
                        cancellationToken: Token
                    ).RetrieveIndexAsync("session")
                ).Select(x => x.CheckpointId)
            );
            return;
        }

        var winner = await CommitOneOfTwoAppendsAsync(connection, append);

        await using var fresh = Open(connection);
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
        Func<DemoContext, string, CancellationToken, Task<ConversationEntry>> append = (
            database,
            text,
            token
        ) =>
            DemoProgram
                .Transcript(database)
                .AppendAsync(
                    Guid.NewGuid(),
                    "message",
                    1,
                    JsonSerializer.SerializeToElement(text),
                    DateTimeOffset.UtcNow,
                    token
                );
        if (provider.SingleWriter)
        {
            var (first, second) = await AppendOneAfterTheOtherAsync(
                connection,
                append,
                sequence => new ConversationEntry
                {
                    PartitionKey = "demo",
                    ConversationKey = "document",
                    Id = Guid.NewGuid(),
                    Sequence = sequence,
                    Type = "message",
                    SchemaVersion = 1,
                    Payload = "{}",
                }
            );
            await using var serialized = Open(connection);
            Assert.Equal(
                new[] { (first.Id, 1L), (second.Id, 2L) },
                (
                    await DemoProgram.Transcript(serialized).ReadAsync(cancellationToken: Token)
                ).Select(x => (x.Id, x.Sequence))
            );
            return;
        }

        var winner = await CommitOneOfTwoAppendsAsync(connection, append);

        await using var fresh = Open(connection);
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
        var options = Options(connection, new AppendRendezvous(parties: 1));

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

        await using var fresh = Open(connection);
        var retained = Assert.Single(
            await DemoProgram.Transcript(fresh).ReadAsync(cancellationToken: Token)
        );
        Assert.Equal("\"kept\"", retained.Payload);
    }

    private async Task<TResult> CommitOneOfTwoAppendsAsync<TResult>(
        string connection,
        Func<DemoContext, string, CancellationToken, Task<TResult>> append
    )
    {
        var rendezvous = new AppendRendezvous();
        // The runtime options, so both appends pass the save guards before they meet.
        var options = Options(connection, rendezvous);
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
            Assert.True(
                provider.IsUniqueViolation(
                    Assert.IsAssignableFrom<DbException>(error.InnerException)
                ),
                error.InnerException?.Message
            );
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

    // A single-writer database holds its write lock from BEGIN, so a second writer cannot begin
    // while the first is open: two unlocked appends cannot overlap, and the second reads the
    // first's committed sequence. The unique sequence index still refuses a duplicate row.
    private async Task<(TResult First, TResult Second)> AppendOneAfterTheOtherAsync<TResult>(
        string connection,
        Func<DemoContext, string, CancellationToken, Task<TResult>> append,
        Func<long, object> duplicate
    )
    {
        await using var first = Open(connection);
        await using var second = Open(connection);
        var firstTransaction = await first.Database.BeginTransactionAsync(Token);
        // EF's SQLite provider begins synchronously, so the blocked writer waits on another thread.
        var secondBegin = Task.Run(() => second.Database.BeginTransactionAsync(Token), Token);
        await Task.Delay(TimeSpan.FromMilliseconds(500), Token);
        Assert.False(secondBegin.IsCompleted, "The second writer must wait for the first.");

        var firstResult = await append(first, "first", Token);
        await firstTransaction.CommitAsync(Token);
        await firstTransaction.DisposeAsync();
        await using var secondTransaction = await secondBegin.WaitAsync(
            TimeSpan.FromSeconds(10),
            Token
        );
        var secondResult = await append(second, "second", Token);
        await secondTransaction.CommitAsync(Token);

        await using var writer = Open(connection);
        writer.Add(duplicate(1));
        var error = await Assert.ThrowsAsync<DbUpdateException>(() =>
            writer.SaveChangesAsync(Token)
        );
        Assert.True(
            provider.IsUniqueViolation(Assert.IsAssignableFrom<DbException>(error.InnerException)),
            error.InnerException?.Message
        );
        return (firstResult, secondResult);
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
