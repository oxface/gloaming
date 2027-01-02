using System.Data.Common;
using System.Text.Json;
using Gloaming.Agents.EntityFrameworkCore;
using Gloaming.Agents.Workflows.EntityFrameworkCore;
using Gloaming.Conversations.EntityFrameworkCore;
using Gloaming.Samples.AgentPersistenceDemo;
using Gloaming.Tests.Infrastructure;
using Microsoft.Agents.AI;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.AI;

namespace Gloaming.Agents.Behaviour;

// What a caller who cancelled receives when a store call is refused at the same time.
public abstract class StoreCancellationBehaviour(TestDatabase provider) : PersistenceProof(provider)
{
    // Save guards and interceptors run inside the store's save, where a refusal looks like the exception
    // that SqlClient can throw for a cancelled statement.
    [Theory]
    [InlineData("history store", "history")]
    [InlineData("checkpoint append", "checkpoint")]
    [InlineData("transcript append", "entry")]
    public async Task StoreSave_RefusedAfterTheCallerCancelled_ThrowsTheCallersCancellationAndStoresNoRow(
        string operation,
        string record
    )
    {
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var refusal = new InvalidOperationException("refused by the consumer");
        await using var database = new DemoContext(
            Options(await DatabaseAsync(), new CancelThenRefuse(caller, refusal))
        );
        var run = await OperationAsync(database, operation);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);

        var cancelled = await Assert.ThrowsAsync<OperationCanceledException>(() =>
            run(caller.Token)
        );

        Assert.Equal(caller.Token, cancelled.CancellationToken);
        Assert.Same(refusal, cancelled.InnerException);
        Assert.Equal(0, await CountAsync(database, record));
    }

    // Without the caller's transaction EF commits the save before it calls the interceptor, so the
    // cancellation doesn't say that the row is missing.
    [Theory]
    [InlineData("history store", "history")]
    [InlineData("checkpoint append", "checkpoint")]
    public async Task StoreSave_FailingAfterItsOwnCommitWithTheTokenCancelled_ThrowsTheCallersCancellationAndKeepsTheRow(
        string operation,
        string record
    )
    {
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var failure = new InvalidOperationException("failed after the save");
        await using var database = new DemoContext(
            Options(await DatabaseAsync(), new CancelThenFailAfterTheSave(caller, failure))
        );
        var run = await OperationAsync(database, operation);

        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            run(caller.Token)
        );

        Assert.Equal(caller.Token, cancelled.CancellationToken);
        Assert.Same(failure, cancelled.InnerException);
        Assert.Equal(1, await CountAsync(database, record));
    }

    public static TheoryData<string, string> JoinedOperations { get; } =
        new MatrixTheoryData<string, string>(
            ["another token", "statement", "wrapped statement"],
            ["history store", "checkpoint append", "transcript append"]
        );

    // The store's own context joins the caller's transaction, and an interceptor of the consumer
    // sees that on each provider's own path.
    [Theory]
    [MemberData(nameof(JoinedOperations))]
    public async Task TransactionJoin_ReportingTheCancellationItsOwnWay_ThrowsTheCallersCancellation(
        string reported,
        string operation
    )
    {
        var failure = Reported(reported);
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
        await using var database = new DemoContext(
            Options(await DatabaseAsync(), new CancelThenFailTheJoin(caller, failure))
        );
        var run = await OperationAsync(database, operation);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);

        var cancelled = await Assert.ThrowsAsync<OperationCanceledException>(() =>
            run(caller.Token)
        );

        Assert.Equal(caller.Token, cancelled.CancellationToken);
        Assert.Same(failure, cancelled.InnerException);
    }

    [Theory]
    [InlineData("checkpoint")]
    [InlineData("checkpoint index")]
    [InlineData("checkpoint append")]
    [InlineData("transcript read")]
    [InlineData("transcript read backwards")]
    [InlineData("transcript read whole")]
    [InlineData("transcript append")]
    [InlineData("transcript append with a head")]
    [InlineData("transcript removal")]
    [InlineData("history removal")]
    [InlineData("checkpoint removal")]
    [InlineData("history load")]
    [InlineData("history store")]
    public async Task StoreOperation_WithACancelledTokenAfterTheTransactionEndedUnderneathEf_IsRejected(
        string operation
    )
    {
        await using var database = OpenFor(operation, await DatabaseAsync());
        var run = await OperationAsync(database, operation);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        await transaction.GetDbTransaction().CommitAsync(Token);
        using var caller = new CancellationTokenSource();
        await caller.CancelAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() => run(caller.Token));
    }

    // A transcript removal requires the heads, and an append has a path with them and one without.
    protected DemoContext OpenFor(string operation, string connection) =>
        operation is "transcript removal" or "transcript append with a head"
            ? OpenWithHeads(connection)
            : Open(connection);

    // Stores what the operation reads first and returns the operation.
    protected static async Task<Func<CancellationToken, Task>> OperationAsync(
        DemoContext database,
        string operation
    )
    {
        if (operation == "history removal")
            return caller =>
                AgentHistoryRetention.DeleteBatchAsync(
                    database,
                    "demo",
                    "document",
                    [],
                    1,
                    DateTimeOffset.UnixEpoch,
                    10,
                    caller
                );
        if (operation == "checkpoint removal")
            return caller =>
                AgentCheckpointRetention.DeleteBatchAsync(
                    database,
                    "demo",
                    "document",
                    [],
                    1,
                    DateTimeOffset.UnixEpoch,
                    10,
                    caller
                );

        var payload = JsonSerializer.SerializeToElement("value");
        if (operation.StartsWith("checkpoint", StringComparison.Ordinal))
        {
            var parent = operation is "checkpoint" or "checkpoint append to a parent"
                ? await Checkpoints(Token).CreateCheckpointAsync("session", payload)
                : null;
            return operation switch
            {
                "checkpoint" => async caller =>
                    await Checkpoints(caller).RetrieveCheckpointAsync("session", parent!),
                "checkpoint index" => async caller =>
                    await Checkpoints(caller).RetrieveIndexAsync("session"),
                _ => async caller =>
                    await Checkpoints(caller).CreateCheckpointAsync("session", payload, parent),
            };
        }

        if (operation == "transcript read")
            return caller => Transcript(database).ReadAsync(cancellationToken: caller);
        if (operation == "transcript read backwards")
            return caller => Transcript(database).ReadBeforeAsync(cancellationToken: caller);
        if (operation == "transcript read whole")
            return async caller =>
                await Transcript(database).ReadAllAsync(caller).CountAsync(CancellationToken.None);
        if (operation == "transcript removal")
            return caller =>
                ConversationTranscriptRetention.DeleteBatchAsync(
                    database,
                    "demo",
                    DateTimeOffset.UnixEpoch,
                    10,
                    caller
                );
        if (operation is "transcript append" or "transcript append with a head")
            return caller =>
                Transcript(database)
                    .AppendAsync(
                        Guid.NewGuid(),
                        "message",
                        1,
                        payload,
                        DateTimeOffset.UnixEpoch,
                        caller
                    );

        var agent = new ChatClientAgent(new RecordingClient());
        var session = await agent.CreateSessionAsync(Token);
        var history = History(database);
        ChatMessage question = new(ChatRole.User, "question");
#pragma warning disable MAAI001 // The native hooks load and store one snapshot directly.
        if (operation == "history store")
            return async caller =>
                await history.InvokedAsync(new(agent, session, [question], []), caller);

        // A session without a stored snapshot is loaded without a statement.
        await history.InvokedAsync(new(agent, session, [question], []), Token);
        return async caller => await history.InvokingAsync(new(agent, session, []), caller);
#pragma warning restore MAAI001

        EfCheckpointStore<DemoContext> Checkpoints(CancellationToken caller) =>
            new(database, database.Contexts, "demo", "document", cancellationToken: caller);
    }

    private static Exception Reported(string reported) =>
        reported switch
        {
            "another token" => new OperationCanceledException(
                new CancellationToken(canceled: true)
            ),
            "statement" => new CancelledStatement(),
            _ => new InvalidDataException("The read failed.", new CancelledStatement()),
        };

    private sealed class CancelledStatement() : DbException("Operation cancelled by user.");

    private sealed class CancelThenFailTheJoin(CancellationTokenSource caller, Exception failure)
        : DbTransactionInterceptor
    {
        public override async ValueTask<DbTransaction> TransactionUsedAsync(
            DbConnection connection,
            TransactionEventData eventData,
            DbTransaction result,
            CancellationToken cancellationToken = default
        )
        {
            await caller.CancelAsync();
            throw failure;
        }
    }

    private sealed class CancelThenRefuse(CancellationTokenSource caller, Exception refusal)
        : SaveChangesInterceptor
    {
        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            await caller.CancelAsync();
            throw refusal;
        }
    }

    private sealed class CancelThenFailAfterTheSave(
        CancellationTokenSource caller,
        Exception failure
    ) : SaveChangesInterceptor
    {
        public override async ValueTask<int> SavedChangesAsync(
            SaveChangesCompletedEventData eventData,
            int result,
            CancellationToken cancellationToken = default
        )
        {
            await caller.CancelAsync();
            throw failure;
        }
    }
}
