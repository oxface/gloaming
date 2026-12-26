using System.Data.Common;
using System.Text.Json;
using Gloaming.Agents.Workflows.EntityFrameworkCore;
using Gloaming.Conversations.EntityFrameworkCore;
using Gloaming.Samples.AgentPersistenceDemo;
using Gloaming.Tests.Infrastructure;
using Microsoft.Agents.AI.Workflows;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using DemoProgram = Gloaming.Samples.AgentPersistenceDemo.AdoptionJourney;

namespace Gloaming.Agents.Behaviour;

// What only a database with concurrent writers can show: PostgreSQL's and SQL Server's suites
// derive this class.
public abstract partial class ServerPersistenceBehaviour(TestDatabase provider)
    : PersistenceBehaviour(provider)
{
    [Fact]
    public async Task DuplicateCheckpointSequence_FromAnUnlockedWriter_IsRejectedByTheUniqueIndex()
    {
        var connection = await DatabaseAsync();
        Func<DemoContext, string, CancellationToken, Task<CheckpointInfo>> append = (
            database,
            text,
            token
        ) =>
            new EfCheckpointStore<DemoContext>(
                database,
                database.Contexts,
                "demo",
                "document",
                cancellationToken: token
            )
                .CreateCheckpointAsync("session", JsonSerializer.SerializeToElement(text))
                .AsTask();
        var winner = await CommitOneOfTwoAppendsAsync(connection, append);

        await using var fresh = Open(connection);
        var store = new EfCheckpointStore<DemoContext>(
            fresh,
            fresh.Contexts,
            "demo",
            "document",
            cancellationToken: Token
        );
        var retained = Assert.Single(await store.RetrieveIndexAsync("session"));
        Assert.Equal(winner.CheckpointId, retained.CheckpointId);
    }

    [Fact]
    public async Task DuplicateTranscriptSequence_FromAnUnlockedWriter_IsRejectedByTheUniqueIndex()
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
        var winner = await CommitOneOfTwoAppendsAsync(connection, append);

        await using var fresh = Open(connection);
        var retained = Assert.Single(
            await DemoProgram.Transcript(fresh).ReadAsync(cancellationToken: Token)
        );
        Assert.Equal(winner.Id, retained.Id);
        Assert.Equal(1L, retained.Sequence);
    }

    [Fact]
    public async Task KeyColumns_InTheProviderSchema_CarryTheLimitWhereTheDatabaseDeclaresLength()
    {
        var connection = await DatabaseAsync();
        await using var database = Open(connection);
        string sql = Provider.TextColumnLengthsSql(
            "documents",
            ["agent_history", "agent_checkpoints", "conversation_entries"]
        );
        var columns = await database.Database.SqlQueryRaw<string>(sql).ToArrayAsync(Token);
        string[] bounded =
        [
            "agent_checkpoints.checkpoint_id=200",
            "agent_checkpoints.conversation_key=200",
            "agent_checkpoints.parent_id=200",
            "agent_checkpoints.partition_key=200",
            "agent_checkpoints.payload=",
            "agent_checkpoints.session_id=200",
            "agent_history.agent_key=200",
            "agent_history.conversation_key=200",
            "agent_history.id=200",
            "agent_history.messages=",
            "agent_history.parent_id=200",
            "agent_history.partition_key=200",
            "agent_history.session_key=200",
            "conversation_entries.conversation_key=200",
            "conversation_entries.partition_key=200",
            "conversation_entries.payload=",
            "conversation_entries.type=100",
        ];

        Assert.Equal(bounded, columns.Order(StringComparer.Ordinal));
    }

    // The document lock fails once the second writer's bounded wait elapses.
    protected override async Task AssertSecondWriterRefusedAsync(string connection)
    {
        await using var second = Open(connection);
        await using var transaction = await second.Database.BeginTransactionAsync(Token);
        await second.Database.ExecuteSqlRawAsync(Provider.LockWaitSql(100), Token);
        var refused = await Assert.ThrowsAnyAsync<Exception>(() =>
            LockDocumentAsync(second, Token)
        );
        AssertLockRefused(refused);
    }

    // How this database reports a lock wait that timed out.
    protected abstract void AssertLockRefused(Exception refused);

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
                Provider.IsUniqueViolation(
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

    private sealed class AppendRendezvous : SaveChangesInterceptor
    {
        private readonly TaskCompletionSource _ready = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        private int _arrivals;

        public bool BothReady => _ready.Task.IsCompletedSuccessfully;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            // Each store has chosen its sequence from the same committed state; neither has inserted yet.
            if (Interlocked.Increment(ref _arrivals) == 2)
                _ready.SetResult();

            await _ready.Task.WaitAsync(cancellationToken);
            return result;
        }
    }
}
