using System.Data.Common;
using System.Text.Json;
using Gloaming.Agents.Behaviour;
using Gloaming.Agents.EntityFrameworkCore;
using Gloaming.Agents.Workflows.EntityFrameworkCore;
using Gloaming.Conversations.EntityFrameworkCore;
using Gloaming.Samples.AgentPersistenceDemo;
using Gloaming.Tests.Infrastructure;
using Microsoft.Agents.AI;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;

namespace Gloaming.Agents.Sqlite.Tests;

// What the caller of a store's write receives when the consumer's code that the store calls with
// the token fails: the reducer of the messages, the factory of the store's own context, and the
// save that this context overrides. The database decides nothing here, so SQLite stands for all of
// them.
public sealed class ConsumerCodeCancellationTests(SqliteFixture sqlite)
    : PersistenceProof(new SqliteDatabase(sqlite))
{
    private static readonly string[] Writes =
    [
        "history store",
        "checkpoint append",
        "transcript append",
    ];

    // Each of them can throw before it returns its task, and a reducer after it returned its
    // sequence.
    private static readonly (string Code, string Write)[] Calls =
    [
        ("reducer", "history store"),
        ("reducer before its task", "history store"),
        ("reducer's sequence", "history store"),
        .. Writes.Select(write => ("factory", write)),
        .. Writes.Select(write => ("factory before its task", write)),
        .. Writes.Select(write => ("save", write)),
        .. Writes.Select(write => ("save before its task", write)),
    ];

    public static TheoryData<string, string> Code { get; } = new(Calls);

    public static TheoryData<string, string> CodeWithItsOwnRefusal { get; } =
        new(Calls.Where(call => !call.Code.StartsWith("save", StringComparison.Ordinal)));

    public static TheoryData<string, string, string> CodeAndReports { get; } =
        new(
            Calls.SelectMany(
                _ => (string[])["another token", "statement", "wrapped statement"],
                (call, reported) => (call.Code, call.Write, reported)
            )
        );

    [Theory]
    [MemberData(nameof(CodeAndReports))]
    public async Task ConsumerCode_ReportingTheCancellationItsOwnWay_ThrowsTheCallersCancellation(
        string code,
        string write,
        string reported
    )
    {
        Exception failure = reported switch
        {
            "another token" => new OperationCanceledException(
                new CancellationToken(canceled: true)
            ),
            "statement" => new CancelledStatement(),
            _ => new InvalidDataException("The read failed.", new CancelledStatement()),
        };

        var (caller, thrown) = await WriteAsync(code, write, failure, cancel: true);

        var cancelled = Assert.IsType<OperationCanceledException>(thrown);
        Assert.Equal(caller, cancelled.CancellationToken);
        Assert.Same(failure, cancelled.InnerException);
    }

    // A refusal from inside a save looks like EF's own failure for a cancelled statement, so only
    // the reducer and the factory keep theirs.
    [Theory]
    [MemberData(nameof(CodeWithItsOwnRefusal))]
    public async Task ConsumerCode_RefusingAfterTheCallerCancelled_ThrowsTheRefusal(
        string code,
        string write
    )
    {
        var refusal = new InvalidOperationException("refused by the consumer");

        var (_, thrown) = await WriteAsync(code, write, refusal, cancel: true);

        Assert.Same(refusal, thrown);
    }

    [Theory]
    [MemberData(nameof(Code))]
    public async Task ConsumerCode_FailingWithoutCancellation_ThrowsThatFailure(
        string code,
        string write
    )
    {
        var failure = new CancelledStatement();

        var (_, thrown) = await WriteAsync(code, write, failure, cancel: false);

        Assert.Same(failure, thrown);
    }

    private async Task<(CancellationToken Caller, Exception? Thrown)> WriteAsync(
        string code,
        string write,
        Exception failure,
        bool cancel
    )
    {
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var consumer = new Consumer(
            Provider.Use(new DbContextOptionsBuilder<OwnContext>(), await DatabaseAsync()).Options,
            code,
            cancel ? caller : null,
            failure
        );
        await using var database = consumer.CreateDbContext();
        await using var transaction = await database.Database.BeginTransactionAsync(Token);

        var thrown = await Record.ExceptionAsync(() =>
            write switch
            {
                "history store" => StoreHistoryAsync(database, consumer, caller.Token),
                "checkpoint append" => new EfCheckpointStore<OwnContext>(
                    database,
                    consumer,
                    "demo",
                    "document",
                    cancellationToken: caller.Token
                )
                    .CreateCheckpointAsync("session", JsonElement.Parse("1"))
                    .AsTask(),
                _ => new EfConversationTranscript<OwnContext>(
                    database,
                    consumer,
                    "demo",
                    "document"
                ).AppendAsync(
                    Guid.NewGuid(),
                    "message",
                    1,
                    JsonElement.Parse("1"),
                    DateTimeOffset.UnixEpoch,
                    caller.Token
                ),
            }
        );

        return (caller.Token, thrown);
    }

    private static async Task StoreHistoryAsync(
        OwnContext database,
        Consumer consumer,
        CancellationToken caller
    )
    {
        var agent = new ChatClientAgent(new RecordingClient());
        var session = await agent.CreateSessionAsync(Token);
        var history = new EfChatHistoryProvider<OwnContext>(
            database,
            consumer,
            "demo",
            "document",
            "editor",
            consumer
        );
        ChatMessage question = new(ChatRole.User, "question");
#pragma warning disable MAAI001 // The native hook stores one snapshot directly.
        await history.InvokedAsync(new(agent, session, [question], []), caller);
#pragma warning restore MAAI001
    }

    private sealed class CancelledStatement() : DbException("Operation cancelled by user.");

    // All the consumer's code around a write. The named part fails, after it cancelled the caller
    // if one is given.
    private sealed class Consumer(
        DbContextOptions<OwnContext> options,
        string failing,
        CancellationTokenSource? caller,
        Exception failure
    ) : IDbContextFactory<OwnContext>, IChatReducer
    {
        public OwnContext CreateDbContext() => new(options, this);

        public Task<OwnContext> CreateDbContextAsync(CancellationToken cancellationToken) =>
            RunAsync("factory", () => Task.FromResult(CreateDbContext()));

        public Task<IEnumerable<ChatMessage>> ReduceAsync(
            IEnumerable<ChatMessage> messages,
            CancellationToken cancellationToken
        ) =>
            RunAsync("reducer", () =>
                Task.FromResult(failing == "reducer's sequence" ? FailAfter(messages) : messages)
            );

        public Task<int> SaveAsync(Func<Task<int>> save) => RunAsync("save", save);

        private Task<T> RunAsync<T>(string code, Func<Task<T>> run)
        {
            if (failing == $"{code} before its task")
                Fail();

            return failing == code ? FailAsync<T>() : run();
        }

        private IEnumerable<ChatMessage> FailAfter(IEnumerable<ChatMessage> messages)
        {
            foreach (var message in messages)
                yield return message;

            Fail();
        }

        private void Fail()
        {
            caller?.Cancel();
            throw failure;
        }

        private async Task<T> FailAsync<T>()
        {
            if (caller is not null)
                await caller.CancelAsync();
            throw failure;
        }
    }

    private sealed class OwnContext(DbContextOptions<OwnContext> options, Consumer consumer)
        : DbContext(options)
    {
        public override Task<int> SaveChangesAsync(CancellationToken cancellationToken = default) =>
            consumer.SaveAsync(() => base.SaveChangesAsync(cancellationToken));

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.ConfigureAgentHistory("documents");
            modelBuilder.ConfigureAgentCheckpoints("documents");
            modelBuilder.ConfigureConversationTranscript("documents");
        }
    }
}
