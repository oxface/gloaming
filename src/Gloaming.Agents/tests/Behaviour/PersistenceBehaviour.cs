using System.Data.Common;
using System.Text.Json;
using Gloaming.Agents.EntityFrameworkCore;
using Gloaming.Agents.Workflows;
using Gloaming.Agents.Workflows.EntityFrameworkCore;
using Gloaming.Conversations.EntityFrameworkCore;
using Gloaming.Samples.AgentPersistenceDemo;
using Gloaming.Tests.Infrastructure;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Workflows;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.AI;
using DemoProgram = Gloaming.Samples.AgentPersistenceDemo.AdoptionJourney;

namespace Gloaming.Agents.Behaviour;

// The agent history, checkpoint and transcript stores on each database, through the sample's
// consumer context. SQLite's suite derives it; PostgreSQL's and SQL Server's derive
// ServerPersistenceBehaviour.
public abstract partial class PersistenceBehaviour(TestDatabase provider)
{
    protected static CancellationToken Token => TestContext.Current.CancellationToken;

    protected TestDatabase Provider => provider;

    protected async Task<string> DatabaseAsync()
    {
        var connection = await provider.CreateDatabaseAsync(Token);
        await using var database = Open(connection);
        await database.Database.EnsureCreatedAsync(Token);
        return connection;
    }

    // The sample's runtime options on this database.
    protected DbContextOptions<DemoContext> Options(
        string connection,
        params IInterceptor[] interceptors
    ) => DemoContext.Options(options => provider.Use(options, connection), interceptors);

    protected DemoContext Open(string connection, string partition = "demo") =>
        new(Options(connection), partition);

    [Fact]
    public async Task ReconstructedWorkflow_RefinedThenAccepted_KeepsContextAndAcceptsWithoutAModelCall()
    {
        await DemoProgram.RunJourneyAsync(Options(await DatabaseAsync()), LockDocumentAsync, Token);
    }

    [Fact]
    public async Task Branch_FromAnEarlierCheckpoint_ExcludesLaterContext()
    {
        var connection = await DatabaseAsync();
        var client = new RecordingClient();
        CheckpointInfo earlier;
        string earlierRequest;
        await using (var database = Open(connection))
        {
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            var head = new DocumentHead();
            database.Add(head);
            var events = await NativeWorkflowExecution.StartAsync(
                DemoWorkflow.Build(database, client),
                new DraftInput("original-workflow-marker"),
                DemoProgram.Manager(database, Token),
                cancellationToken: Token
            );
            DemoWorkflow.Capture(head, events);
            earlier = new(head.SessionId, head.CheckpointId);
            earlierRequest = head.RequestId;
            await database.SaveChangesAsync(Token);
            await transaction.CommitAsync(Token);
        }

        await using (var database = Open(connection))
        {
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            var head = await database.Set<DocumentHead>().SingleAsync(Token);
            var events = await NativeWorkflowExecution.ResumeAsync<ReviewRequest, ReviewResponse>(
                DemoWorkflow.Build(database, client),
                earlier,
                DemoProgram.Manager(database, Token),
                earlierRequest,
                new(false, "later-workflow-marker"),
                cancellationToken: Token
            );
            DemoWorkflow.Capture(head, events);
            await database.SaveChangesAsync(Token);
            await transaction.CommitAsync(Token);
        }

        await using (var database = Open(connection))
        {
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            var head = await database.Set<DocumentHead>().SingleAsync(Token);
            var events = await NativeWorkflowExecution.ResumeAsync<ReviewRequest, ReviewResponse>(
                DemoWorkflow.Build(database, client),
                earlier,
                DemoProgram.Manager(database, Token),
                earlierRequest,
                new(false, "independent-branch"),
                cancellationToken: Token
            );
            DemoWorkflow.Capture(head, events);
            await database.SaveChangesAsync(Token);
            await transaction.CommitAsync(Token);
            Assert.Contains(
                "original-workflow-marker",
                client.Inputs[^1],
                StringComparison.Ordinal
            );
            Assert.DoesNotContain(
                "later-workflow-marker",
                client.Inputs[^1],
                StringComparison.Ordinal
            );
            Assert.Equal(3, await database.Set<AgentHistorySnapshot>().CountAsync(Token));
        }
    }

    [Fact]
    public async Task RestoredSession_FromBeforeALaterTurn_ReadsNoLaterOrForeignContext()
    {
        var connection = await DatabaseAsync();
        var client = new RecordingClient();
        JsonElement earlier;
        string sessionKey;
        await using (var database = Open(connection))
        {
            var agent = Agent(database, client);
            var session = await agent.CreateSessionAsync(Token);
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            await agent.RunAsync("original-marker", session, cancellationToken: Token);
            earlier = await agent.SerializeSessionAsync(session, cancellationToken: Token);
            Assert.DoesNotContain(
                "original-marker",
                earlier.GetRawText(),
                StringComparison.Ordinal
            );
            sessionKey = (
                await database.Set<AgentHistorySnapshot>().AsNoTracking().SingleAsync(Token)
            ).SessionKey;
            await agent.RunAsync("later-marker", session, cancellationToken: Token);
            await transaction.CommitAsync(Token);
        }

        await using (var database = Open(connection))
        {
            var agent = Agent(database, client);
            var session = await agent.DeserializeSessionAsync(earlier, cancellationToken: Token);
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            await agent.RunAsync("branch-marker", session, cancellationToken: Token);
            await transaction.CommitAsync(Token);
            Assert.Contains("original-marker", client.Inputs[^1], StringComparison.Ordinal);
            Assert.DoesNotContain("later-marker", client.Inputs[^1], StringComparison.Ordinal);
            Assert.Equal(3, await database.Set<AgentHistorySnapshot>().CountAsync(Token));
        }

        int calls = client.Inputs.Count;
        foreach (var scope in new[] { ("foreign", "document"), ("demo", "foreign") })
        {
            await using var database = Open(connection, scope.Item1);
            var agent = Agent(database, client, scope.Item2);
            var session = await agent.DeserializeSessionAsync(earlier, cancellationToken: Token);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                agent.RunAsync("denied", session, cancellationToken: Token)
            );
            Assert.Equal(calls, client.Inputs.Count);
        }

        await using (var database = Open(connection))
        {
            var wrongSession = JsonDocument.Parse(
                earlier.GetRawText().Replace(sessionKey, "wrong-session", StringComparison.Ordinal)
            );
            var agent = Agent(database, client);
            var session = await agent.DeserializeSessionAsync(
                wrongSession.RootElement,
                cancellationToken: Token
            );
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                agent.RunAsync("denied", session, cancellationToken: Token)
            );
            Assert.Equal(calls, client.Inputs.Count);
            wrongSession.Dispose();
        }

        await using (var database = Open(connection))
        {
            var agent = Agent(database, client, agentKey: "other-agent");
            var session = await agent.DeserializeSessionAsync(earlier, cancellationToken: Token);
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            await agent.RunAsync("new-agent", session, cancellationToken: Token);
            Assert.DoesNotContain("original-marker", client.Inputs[^1], StringComparison.Ordinal);
            await transaction.RollbackAsync(Token);
        }
    }

    [Fact]
    public async Task HistoryAndTranscript_WithToolCallsOrAReducer_KeepToolMessagesAndEntryButDropReducedContext()
    {
        var connection = await DatabaseAsync();
        await using var database = Open(connection);
        var client = new RecordingClient();
        var provider = new EfChatHistoryProvider<DemoContext>(
            database,
            database.Contexts,
            "demo",
            "tools",
            "editor"
        );
        var agent = new ChatClientAgent(client);
        var session = await agent.CreateSessionAsync(Token);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
#pragma warning disable MAAI001 // Deliberately exercise the native typed-message persistence boundary.
        await provider.InvokedAsync(
            new(
                agent,
                session,
                [new(ChatRole.User, "Find it")],
                [
                    new(
                        ChatRole.Assistant,
                        [
                            new FunctionCallContent(
                                "call-1",
                                "lookup",
                                new Dictionary<string, object?> { ["key"] = "item" }
                            ),
                        ]
                    ),
                    new(ChatRole.Tool, [new FunctionResultContent("call-1", "found")]),
                    new(ChatRole.Assistant, "Found it"),
                ]
            ),
            Token
        );
        var messages = (await provider.InvokingAsync(new(agent, session, []), Token)).ToArray();
#pragma warning restore MAAI001
        Assert.Equal(4, messages.Length);
        Assert.Equal(
            "lookup",
            Assert.IsType<FunctionCallContent>(messages[1].Contents.Single()).Name
        );
        Assert.Equal(
            "call-1",
            Assert.IsType<FunctionResultContent>(messages[2].Contents.Single()).CallId
        );
        Assert.Equal("Found it", messages[3].Text);

        var transcript = new EfConversationTranscript<DemoContext>(
            database,
            database.Contexts,
            "demo",
            "reduction"
        );
        var entry = await transcript.AppendAsync(
            Guid.NewGuid(),
            "proposal",
            7,
            JsonSerializer.SerializeToElement(new { text = "retained artifact" }),
            DateTimeOffset.UtcNow,
            Token
        );
        var reducedAgent = Agent(database, client, "reduction", reducer: new LastTurnReducer());
        var reducedSession = await reducedAgent.CreateSessionAsync(Token);
        await reducedAgent.RunAsync("old-context", reducedSession, cancellationToken: Token);
        await reducedAgent.RunAsync("new-context", reducedSession, cancellationToken: Token);
        await reducedAgent.RunAsync("next-context", reducedSession, cancellationToken: Token);
        Assert.DoesNotContain("old-context", client.Inputs[^1], StringComparison.Ordinal);
        Assert.Contains("new-context", client.Inputs[^1], StringComparison.Ordinal);
        await transaction.CommitAsync(Token);

        await using var fresh = Open(connection);
        var visible = Assert.Single(
            await new EfConversationTranscript<DemoContext>(
                fresh,
                fresh.Contexts,
                "demo",
                "reduction"
            ).ReadAsync(cancellationToken: Token)
        );
        Assert.Equal(entry.Id, visible.Id);
        Assert.Equal(7, visible.SchemaVersion);
        Assert.Contains("retained artifact", visible.Payload, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Checkpoint_NestedBeyondTheReaderDepth_IsRejectedWithoutTracking()
    {
        var connection = await DatabaseAsync();
        await using var database = Open(connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        var store = new EfCheckpointStore<DemoContext>(
            database,
            database.Contexts,
            "demo",
            "document",
            cancellationToken: Token
        );
        using var value = JsonDocument.Parse(
            new string('[', 65) + new string(']', 65),
            new JsonDocumentOptions { MaxDepth = 128 }
        );

        await Assert.ThrowsAnyAsync<JsonException>(async () =>
            await store.CreateCheckpointAsync("session", value.RootElement)
        );

        Assert.Empty(database.ChangeTracker.Entries<AgentCheckpoint>());
        Assert.Empty(await database.Set<AgentCheckpoint>().ToArrayAsync(Token));
    }

    [Fact]
    public async Task Checkpoint_AtTheReaderDepthLimit_RoundTripsThroughAFreshContext()
    {
        var connection = await DatabaseAsync();
        using var value = JsonDocument.Parse(new string('[', 64) + new string(']', 64));
        CheckpointInfo key;
        await using (var database = Open(connection))
        {
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            key = await new EfCheckpointStore<DemoContext>(
                database,
                database.Contexts,
                "demo",
                "document",
                cancellationToken: Token
            ).CreateCheckpointAsync("session", value.RootElement);
            await transaction.CommitAsync(Token);
        }

        await using var fresh = Open(connection);
        var restored = await new EfCheckpointStore<DemoContext>(
            fresh,
            fresh.Contexts,
            "demo",
            "document",
            cancellationToken: Token
        ).RetrieveCheckpointAsync("session", key);
        Assert.Equal(value.RootElement.GetRawText(), restored.GetRawText());
    }

    [Fact]
    public async Task StoredCheckpoints_ReadByAFreshContext_KeepOrderParentAndPayloadAndStayInScope()
    {
        var connection = await DatabaseAsync();
        await using var database = Open(connection);
        var store = new EfCheckpointStore<DemoContext>(
            database,
            database.Contexts,
            "demo",
            "document",
            cancellationToken: Token
        );
        using var value = JsonDocument.Parse(
            "{\"z\":1,\"nested\":{\"$type\":\"opaque\",\"a\":2},\"a\":3}"
        );
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        var first = await store.CreateCheckpointAsync("session", value.RootElement);
        var second = await store.CreateCheckpointAsync("session", value.RootElement, first);
        var third = await store.CreateCheckpointAsync("session", value.RootElement, first);
        await transaction.CommitAsync(Token);
        await using var fresh = Open(connection);
        var reader = new EfCheckpointStore<DemoContext>(
            fresh,
            fresh.Contexts,
            "demo",
            "document",
            cancellationToken: Token
        );
        Assert.Equal(
            new[] { first.CheckpointId, second.CheckpointId, third.CheckpointId },
            (await reader.RetrieveIndexAsync("session")).Select(x => x.CheckpointId)
        );
        Assert.Equal(
            new[] { second.CheckpointId, third.CheckpointId },
            (await reader.RetrieveIndexAsync("session", first)).Select(x => x.CheckpointId)
        );
        Assert.Equal(
            value.RootElement.GetRawText(),
            (await reader.RetrieveCheckpointAsync("session", first)).GetRawText()
        );
        await Assert.ThrowsAsync<KeyNotFoundException>(async () =>
            await reader.RetrieveCheckpointAsync("other-session", first)
        );
        foreach (var scope in new[] { ("other", "document"), ("demo", "other") })
        {
            var foreign = new EfCheckpointStore<DemoContext>(
                fresh,
                fresh.Contexts,
                scope.Item1,
                scope.Item2,
                cancellationToken: Token
            );
            Assert.Empty(await foreign.RetrieveIndexAsync("session"));
            await Assert.ThrowsAsync<KeyNotFoundException>(async () =>
                await foreign.RetrieveCheckpointAsync("session", first)
            );
        }
    }

    [Fact]
    public async Task CheckpointCreate_WithAParent_AsksWhetherItExistsAndReadsNoPayload()
    {
        var connection = await DatabaseAsync();
        var commands = new RecordedCommands();
        await using var database = new DemoContext(Options(connection, commands));
        var store = new EfCheckpointStore<DemoContext>(
            database,
            database.Contexts,
            "demo",
            "document",
            cancellationToken: Token
        );
        var value = JsonSerializer.SerializeToElement("value");
        var parent = await store.CreateCheckpointAsync("session", value);
        commands.Texts.Clear();

        await store.CreateCheckpointAsync("session", value, parent);

        var queries = commands
            .Texts.Where(x => x.StartsWith("SELECT", StringComparison.Ordinal))
            .ToArray();
        Assert.Contains(queries, x => x.Contains("EXISTS", StringComparison.Ordinal));
        Assert.DoesNotContain(queries, x => x.Contains("payload", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CheckpointParent_NotStoredInThisSessionAndScope_IsRefusedAndStoresNothing()
    {
        await using var database = Open(await DatabaseAsync());
        EfCheckpointStore<DemoContext> Store(string conversation) =>
            new(database, database.Contexts, "demo", conversation, cancellationToken: Token);
        var store = Store("document");
        var value = JsonSerializer.SerializeToElement("value");
        var elsewhere = await Store("other").CreateCheckpointAsync("session", value);
        var other = await store.CreateCheckpointAsync("other-session", value);

        foreach (
            var parent in new[]
            {
                new CheckpointInfo("session", "unknown"),
                elsewhere,
                other,
                new CheckpointInfo("session", other.CheckpointId),
            }
        )
            await Assert.ThrowsAsync<KeyNotFoundException>(async () =>
                await store.CreateCheckpointAsync("session", value, parent)
            );

        Assert.Empty(await store.RetrieveIndexAsync("session"));
    }

    [Fact]
    public async Task StoreWritesAndDocumentHead_WhenTheCallerRollsBack_LeaveNoRows()
    {
        var connection = await DatabaseAsync();
        await using (var database = Open(connection))
        {
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            var head = new DocumentHead();
            database.Add(head);
            var events = await NativeWorkflowExecution.StartAsync(
                DemoWorkflow.Build(database, new RecordingClient()),
                new DraftInput("uncommitted"),
                DemoProgram.Manager(database, Token),
                cancellationToken: Token
            );
            DemoWorkflow.Capture(head, events);
            await DemoProgram
                .Transcript(database)
                .AppendAsync(
                    Guid.NewGuid(),
                    "proposal",
                    3,
                    JsonSerializer.SerializeToElement(head.Proposal),
                    DateTimeOffset.UtcNow,
                    Token
                );
            await transaction.RollbackAsync(Token);
        }

        await using var fresh = Open(connection);
        Assert.Empty(await fresh.Set<AgentHistorySnapshot>().ToArrayAsync(Token));
        Assert.Empty(await fresh.Set<AgentCheckpoint>().ToArrayAsync(Token));
        Assert.Empty(await DemoProgram.Transcript(fresh).ReadAsync(cancellationToken: Token));
        Assert.Empty(await fresh.Set<DocumentHead>().ToArrayAsync(Token));
        await DemoProgram.RunJourneyAsync(Options(connection), LockDocumentAsync, Token);
    }

    [Fact]
    public async Task Transcript_PagedAndGivenADuplicateId_ReadsInAppendOrderAndTheDatabaseRejectsTheDuplicate()
    {
        var connection = await DatabaseAsync();
        Guid id = Guid.NewGuid();
        await using (var database = Open(connection))
        {
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            var store = DemoProgram.Transcript(database);
            await store.AppendAsync(
                id,
                "proposal",
                2,
                JsonSerializer.SerializeToElement(new { value = "first" }),
                DateTimeOffset.UtcNow,
                Token
            );
            await store.AppendAsync(
                Guid.NewGuid(),
                "proposal",
                3,
                JsonSerializer.SerializeToElement(new { value = "second" }),
                DateTimeOffset.UtcNow,
                Token
            );
            await transaction.CommitAsync(Token);
        }

        await using (var database = Open(connection))
        {
            var store = DemoProgram.Transcript(database);
            var first = Assert.Single(await store.ReadAsync(maxCount: 1, cancellationToken: Token));
            var second = Assert.Single(await store.ReadAsync(first.Sequence, 1, Token));
            Assert.Equal(2, first.SchemaVersion);
            Assert.Equal(3, second.SchemaVersion);
            Assert.Empty(
                await new EfConversationTranscript<DemoContext>(
                    database,
                    database.Contexts,
                    "foreign",
                    "document"
                ).ReadAsync(cancellationToken: Token)
            );
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            await Assert.ThrowsAsync<DbUpdateException>(() =>
                store.AppendAsync(
                    id,
                    "proposal",
                    2,
                    JsonSerializer.SerializeToElement("duplicate"),
                    DateTimeOffset.UtcNow,
                    Token
                )
            );
            await transaction.RollbackAsync(Token);
        }

        await using var fresh = Open(connection);
        Assert.Equal(
            2,
            (await DemoProgram.Transcript(fresh).ReadAsync(cancellationToken: Token)).Count
        );
    }

    [Fact]
    public async Task OccurrenceTime_WithANonUtcOffset_IsStoredAsTheSameInstantInUtc()
    {
        var connection = await DatabaseAsync();
        var occurredAt = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.FromHours(3));
        ConversationEntry appended;
        await using (var database = Open(connection))
        {
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            appended = await DemoProgram
                .Transcript(database)
                .AppendAsync(
                    Guid.NewGuid(),
                    "message",
                    1,
                    JsonSerializer.SerializeToElement("value"),
                    occurredAt,
                    Token
                );
            await transaction.CommitAsync(Token);
        }

        await using var fresh = Open(connection);
        var stored = Assert.Single(
            await DemoProgram.Transcript(fresh).ReadAsync(cancellationToken: Token)
        );
        foreach (var value in new[] { appended.OccurredAt, stored.OccurredAt })
        {
            Assert.Equal(TimeSpan.Zero, value.Offset);
            Assert.Equal(occurredAt.UtcDateTime, value.UtcDateTime);
        }
    }

    public static TheoryData<string> TranscriptArgumentCases =>
        [
            "empty-id",
            "blank-type",
            "long-type",
            "zero-schema-version",
            "undefined-payload",
            "negative-cursor",
            "zero-max-count",
            "large-max-count",
        ];

    [Theory]
    [MemberData(nameof(TranscriptArgumentCases))]
    public async Task TranscriptArgument_Invalid_IsRejectedWithoutTracking(string name)
    {
        await using var database = Open(await DatabaseAsync());
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        var transcript = DemoProgram.Transcript(database);
        Task Append(
            Guid? id = null,
            string type = "message",
            int schemaVersion = 1,
            JsonElement? payload = null
        ) =>
            transcript.AppendAsync(
                id ?? Guid.NewGuid(),
                type,
                schemaVersion,
                payload ?? JsonSerializer.SerializeToElement("value"),
                DateTimeOffset.UtcNow,
                Token
            );

        (Type Expected, string Parameter, Func<Task> Call) invalid = name switch
        {
            "empty-id" => (typeof(ArgumentException), "id", () => Append(id: Guid.Empty)),
            "blank-type" => (typeof(ArgumentException), "type", () => Append(type: " ")),
            "long-type" => (typeof(ArgumentException), "type", () => Append(type: new('t', 101))),
            "zero-schema-version" => (typeof(ArgumentOutOfRangeException), "schemaVersion", () =>
                Append(schemaVersion: 0)
            ),
            "undefined-payload" => (typeof(ArgumentException), "payload", () =>
                Append(payload: default(JsonElement))
            ),
            "negative-cursor" => (typeof(ArgumentOutOfRangeException), "afterSequence", () =>
                transcript.ReadAsync(-1, cancellationToken: Token)
            ),
            "zero-max-count" => (typeof(ArgumentOutOfRangeException), "maxCount", () =>
                transcript.ReadAsync(maxCount: 0, cancellationToken: Token)
            ),
            "large-max-count" => (typeof(ArgumentOutOfRangeException), "maxCount", () =>
                transcript.ReadAsync(maxCount: 1001, cancellationToken: Token)
            ),
            _ => throw new ArgumentOutOfRangeException(nameof(name)),
        };

        var thrown = await Assert.ThrowsAnyAsync<Exception>(invalid.Call);
        Assert.Equal(invalid.Expected, thrown.GetType());
        Assert.Equal(invalid.Parameter, ((ArgumentException)thrown).ParamName);
        Assert.Empty(database.ChangeTracker.Entries());
    }

    // The library owns no lock: this is the one proof of the consumer pattern the Agents READMEs
    // document, run through the sample's lock on PostgreSQL and each other suite's own.
    [Fact]
    public async Task SecondWriter_WhileTheSampleDocumentLockIsHeld_IsAdmittedOnlyAfterTheCommit()
    {
        var connection = await DatabaseAsync();
        await using var first = Open(connection);
        await using var firstTransaction = await first.Database.BeginTransactionAsync(Token);
        await LockDocumentAsync(first, Token);
        await AssertSecondWriterRefusedAsync(connection);

        var one = await new EfCheckpointStore<DemoContext>(
            first,
            first.Contexts,
            "demo",
            "document",
            cancellationToken: Token
        ).CreateCheckpointAsync("session", JsonSerializer.SerializeToElement("first"));
        await DemoProgram
            .Transcript(first)
            .AppendAsync(
                Guid.NewGuid(),
                "message",
                1,
                JsonSerializer.SerializeToElement("first"),
                DateTimeOffset.UtcNow,
                Token
            );
        await firstTransaction.CommitAsync(Token);
        await using var second = Open(connection);
        await using var secondTransaction = await second.Database.BeginTransactionAsync(Token);
        await LockDocumentAsync(second, Token);
        // The second writer holds the released lock now.
        await AssertSecondWriterRefusedAsync(connection);

        var two = await new EfCheckpointStore<DemoContext>(
            second,
            second.Contexts,
            "demo",
            "document",
            cancellationToken: Token
        ).CreateCheckpointAsync("session", JsonSerializer.SerializeToElement("second"), one);
        await DemoProgram
            .Transcript(second)
            .AppendAsync(
                Guid.NewGuid(),
                "message",
                1,
                JsonSerializer.SerializeToElement("second"),
                DateTimeOffset.UtcNow,
                Token
            );
        await secondTransaction.CommitAsync(Token);
        await using var fresh = Open(connection);
        Assert.Equal(
            new[] { one.CheckpointId, two.CheckpointId },
            (
                await new EfCheckpointStore<DemoContext>(
                    fresh,
                    fresh.Contexts,
                    "demo",
                    "document",
                    cancellationToken: Token
                ).RetrieveIndexAsync("session")
            ).Select(x => x.CheckpointId)
        );
        Assert.Equal(
            new long[] { 1, 2 },
            (await DemoProgram.Transcript(fresh).ReadAsync(cancellationToken: Token)).Select(x =>
                x.Sequence
            )
        );
    }

    // Serializes a document's writers on this database until the caller's transaction ends.
    protected abstract Task LockDocumentAsync(
        DemoContext database,
        CancellationToken cancellationToken
    );

    // Another writer, started while a transaction holds the document, is refused once its bounded
    // wait elapses. Each suite says how its database refuses it.
    protected abstract Task AssertSecondWriterRefusedAsync(string connection);

    private static ChatClientAgent Agent(
        DemoContext database,
        RecordingClient client,
        string conversation = "document",
        string agentKey = "editor",
        IChatReducer? reducer = null
    ) =>
        new(
            client,
            new ChatClientAgentOptions
            {
                Id = "independent-agent",
                ChatHistoryProvider = new EfChatHistoryProvider<DemoContext>(
                    database,
                    database.Contexts,
                    database.Partition,
                    conversation,
                    agentKey,
                    reducer
                ),
            }
        );

    private sealed class RecordedCommands : DbCommandInterceptor
    {
        public List<string> Texts { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            Texts.Add(command.CommandText);
            return ValueTask.FromResult(result);
        }
    }

    private sealed class LastTurnReducer : IChatReducer
    {
        public Task<IEnumerable<ChatMessage>> ReduceAsync(
            IEnumerable<ChatMessage> messages,
            CancellationToken cancellationToken = default
        ) => Task.FromResult(messages.TakeLast(2));
    }
}
