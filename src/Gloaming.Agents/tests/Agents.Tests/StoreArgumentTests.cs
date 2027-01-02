using System.Text.Json;
using Gloaming.Agents.EntityFrameworkCore;
using Gloaming.Agents.Workflows.EntityFrameworkCore;
using Gloaming.Conversations.EntityFrameworkCore;
using Gloaming.Samples.AgentPersistenceDemo;
using Microsoft.Agents.AI.Workflows;

namespace Gloaming.Agents.Tests;

// Each store checks its keys and arguments before anything opens a database.
public sealed class StoreArgumentTests
{
    private const string Unused = "Host=unused;Database=unused;Username=unused";

    private static readonly string[] RefusedKeys =
    [
        " ",
        new('k', 201),
        "key ",
        "k\tey",
        "key\ud800",
    ];

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Key_OutsideTheRule_IsRejectedNamingItsParameter()
    {
        await using var database = DemoContext.Open(Unused);
        AssertConstructorKey("partitionKey", key => new EfChatHistoryProvider<DemoContext>(
            database,
            database.Contexts,
            key,
            "document",
            "editor"
        ));
        AssertConstructorKey("conversationKey", key => new EfChatHistoryProvider<DemoContext>(
            database,
            database.Contexts,
            "demo",
            key,
            "editor"
        ));
        AssertConstructorKey("agentKey", key => new EfChatHistoryProvider<DemoContext>(
            database,
            database.Contexts,
            "demo",
            "document",
            key
        ));
        AssertConstructorKey("partitionKey", key => new EfCheckpointStore<DemoContext>(
            database,
            database.Contexts,
            key,
            "document",
            cancellationToken: Token
        ));
        AssertConstructorKey("conversationKey", key => new EfCheckpointStore<DemoContext>(
            database,
            database.Contexts,
            "demo",
            key,
            cancellationToken: Token
        ));
        AssertConstructorKey("partitionKey", key => new EfConversationTranscript<DemoContext>(
            database,
            database.Contexts,
            key,
            "document"
        ));
        AssertConstructorKey("conversationKey", key => new EfConversationTranscript<DemoContext>(
            database,
            database.Contexts,
            "demo",
            key
        ));
        var store = new EfCheckpointStore<DemoContext>(
            database,
            database.Contexts,
            "demo",
            "document",
            cancellationToken: Token
        );
        var checkpoint = new CheckpointInfo("session", "checkpoint");
        foreach (string key in RefusedKeys)
        {
            await AssertSessionAsync(() => store.RetrieveIndexAsync(key).AsTask());
            await AssertSessionAsync(() =>
                store
                    .CreateCheckpointAsync(key, JsonSerializer.SerializeToElement("value"))
                    .AsTask()
            );
            await AssertSessionAsync(() => store.RetrieveCheckpointAsync(key, checkpoint).AsTask());
        }

        foreach (string key in RefusedKeys)
        {
            await AssertRemovalAsync("partitionKey", () =>
                ConversationTranscriptRetention.DeleteBatchAsync(
                    database,
                    key,
                    DateTimeOffset.UtcNow,
                    1,
                    Token
                )
            );
            await AssertRemovalAsync("partitionKey", () => RemoveHistory(database, key));
            await AssertRemovalAsync("conversationKey", () =>
                RemoveHistory(database, conversation: key)
            );
            await AssertRemovalAsync("partitionKey", () => RemoveCheckpoints(database, key));
            await AssertRemovalAsync("conversationKey", () =>
                RemoveCheckpoints(database, conversation: key)
            );
        }

        static void AssertKey(string parameter, Action<string> use)
        {
            use(new string('k', 200));
            foreach (string key in RefusedKeys)
                Assert.Equal(parameter, Assert.Throws<ArgumentException>(() => use(key)).ParamName);
        }

        static void AssertConstructorKey(string parameter, Func<string, object> create) =>
            AssertKey(parameter, key => Assert.NotNull(create(key)));

        static async Task AssertSessionAsync(Func<Task> use) =>
            Assert.Equal("sessionId", (await Assert.ThrowsAsync<ArgumentException>(use)).ParamName);

        static async Task AssertRemovalAsync(string parameter, Func<Task> use) =>
            Assert.Equal(parameter, (await Assert.ThrowsAsync<ArgumentException>(use)).ParamName);
    }

    [Theory]
    [InlineData("no-context", "database")]
    [InlineData("no-current", "current")]
    [InlineData("zero-to-keep", "keepNewest")]
    [InlineData("zero-batch", "batchSize")]
    [InlineData("large-batch", "batchSize")]
    public async Task AgentRemovalArgument_Invalid_IsRejectedNamingItsParameter(
        string name,
        string parameter
    )
    {
        await using var unused = DemoContext.Open(Unused);
        var database = name == "no-context" ? null : unused;
        int keep = name == "zero-to-keep" ? 0 : 1;
        int batch = name switch
        {
            "zero-batch" => 0,
            "large-batch" => 1001,
            _ => 1,
        };

        var history = await Assert.ThrowsAnyAsync<ArgumentException>(() =>
            RemoveHistory(
                database!,
                current: name == "no-current" ? null : [],
                keep: keep,
                batch: batch
            )
        );
        var checkpoints = await Assert.ThrowsAnyAsync<ArgumentException>(() =>
            RemoveCheckpoints(
                database!,
                current: name == "no-current" ? null : [],
                keep: keep,
                batch: batch
            )
        );

        Assert.Equal(parameter == "current" ? "currentIds" : parameter, history.ParamName);
        Assert.Equal(parameter, checkpoints.ParamName);
        Assert.Equal(history.GetType(), checkpoints.GetType());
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
            "zero-backward-cursor",
            "zero-backward-max-count",
            "large-backward-max-count",
            "no-removal-context",
            "zero-removal-batch",
            "large-removal-batch",
        ];

    [Theory]
    [MemberData(nameof(TranscriptArgumentCases))]
    public async Task TranscriptArgument_Invalid_IsRejectedWithoutTracking(string name)
    {
        await using var database = DemoContext.Open(Unused);
        var transcript = new EfConversationTranscript<DemoContext>(
            database,
            database.Contexts,
            "demo",
            "document"
        );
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

        static Task Remove(DemoContext context, int batchSize) =>
            ConversationTranscriptRetention.DeleteBatchAsync(
                context,
                "demo",
                DateTimeOffset.UtcNow,
                batchSize,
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
            "zero-backward-cursor" => (typeof(ArgumentOutOfRangeException), "beforeSequence", () =>
                transcript.ReadBeforeAsync(0, cancellationToken: Token)
            ),
            "zero-backward-max-count" => (typeof(ArgumentOutOfRangeException), "maxCount", () =>
                transcript.ReadBeforeAsync(maxCount: 0, cancellationToken: Token)
            ),
            "large-backward-max-count" => (typeof(ArgumentOutOfRangeException), "maxCount", () =>
                transcript.ReadBeforeAsync(maxCount: 1001, cancellationToken: Token)
            ),
            "no-removal-context" => (typeof(ArgumentNullException), "database", () =>
                Remove(null!, 1)
            ),
            "zero-removal-batch" => (typeof(ArgumentOutOfRangeException), "batchSize", () =>
                Remove(database, 0)
            ),
            "large-removal-batch" => (typeof(ArgumentOutOfRangeException), "batchSize", () =>
                Remove(database, 1001)
            ),
            _ => throw new ArgumentOutOfRangeException(nameof(name)),
        };

        var thrown = await Assert.ThrowsAnyAsync<Exception>(invalid.Call);
        Assert.Equal(invalid.Expected, thrown.GetType());
        Assert.Equal(invalid.Parameter, ((ArgumentException)thrown).ParamName);
        Assert.Empty(database.ChangeTracker.Entries());
    }

    private static Task<int> RemoveHistory(
        DemoContext database,
        string partition = "demo",
        string conversation = "document",
        string[]? current = null,
        int keep = 1,
        int batch = 1
    ) =>
        AgentHistoryRetention.DeleteBatchAsync(
            database,
            partition,
            conversation,
            current!,
            keep,
            DateTimeOffset.UtcNow,
            batch,
            Token
        );

    private static Task<int> RemoveCheckpoints(
        DemoContext database,
        string partition = "demo",
        string conversation = "document",
        CheckpointInfo[]? current = null,
        int keep = 1,
        int batch = 1
    ) =>
        AgentCheckpointRetention.DeleteBatchAsync(
            database,
            partition,
            conversation,
            current!,
            keep,
            DateTimeOffset.UtcNow,
            batch,
            Token
        );
}
