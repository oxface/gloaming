using System.Text.Json;
using Gloaming.Conversations.EntityFrameworkCore;
using Gloaming.Samples.AgentPersistenceDemo;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using DemoProgram = Gloaming.Samples.AgentPersistenceDemo.AdoptionJourney;

namespace Gloaming.Agents.Behaviour;

// What the transcript admits, keeps and reads back.
public abstract class TranscriptBehaviour(TestDatabase provider) : PersistenceProof(provider)
{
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

    [Theory]
    [InlineData(4096)]
    [InlineData(null)]
    public async Task TranscriptPayload_AtTheBudgetOrOneUtf8ByteOver_IsAdmittedOnlyAtTheBudget(
        int? configured
    )
    {
        // One MiB unless the store is given another budget.
        int budget = configured ?? 1024 * 1024;
        await using var database = Open(await DatabaseAsync());
        EfConversationTranscript<DemoContext> Transcript(IDbContextFactory<DemoContext> contexts) =>
            configured is { } maxPayloadBytes
                ? new(database, contexts, "demo", "document", maxPayloadBytes)
                : new(database, contexts, "demo", "document");
        var transcript = Transcript(database.Contexts);
        using var within = Checkpoint(budget);
        using var beyond = Checkpoint(budget + 1);
        Task<ConversationEntry> Append(
            EfConversationTranscript<DemoContext> store,
            JsonDocument payload
        ) =>
            store.AppendAsync(
                Guid.NewGuid(),
                "message",
                1,
                payload.RootElement,
                DateTimeOffset.UtcNow,
                Token
            );

        // An append saves through a context of its own, so a refused one must not ask for one.
        await Assert.ThrowsAsync<JsonException>(() => Append(Transcript(new NoContexts()), beyond));
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        var stored = await Append(transcript, within);

        var entry = Assert.Single(await transcript.ReadAsync(cancellationToken: Token));
        Assert.Equal(stored.Id, entry.Id);
        Assert.Equal(within.RootElement.GetRawText(), entry.Payload);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task TranscriptBudget_ZeroOrNegative_IsRejectedNamingItsParameter(int maxBytes)
    {
        await using var database = Open(await DatabaseAsync());

        var error = Assert.Throws<ArgumentOutOfRangeException>(() =>
            new EfConversationTranscript<DemoContext>(
                database,
                database.Contexts,
                "demo",
                "document",
                maxBytes
            )
        );

        Assert.Equal("maxPayloadBytes", error.ParamName);
    }

    // The stores scope their reads with key comparisons the database evaluates, so the column
    // collation decides what an opaque key matches. PostgreSQL and SQLite compare text exactly by
    // default. SQL Server's default collation ignores case, and its = ignores trailing spaces
    // under every collation, so there keys that differ only so read one scope.
    [Theory]
    [InlineData("demo", "DOCUMENT")]
    [InlineData("DEMO", "document")]
    [InlineData("demo", "document ")]
    [InlineData("demo ", "document")]
    public async Task TranscriptEntry_ReadByAKeyOfOtherCaseOrTrailingSpaces_IsFoundOnlyWhereTheDatabaseEquatesKeys(
        string partition,
        string conversation
    )
    {
        var connection = await DatabaseAsync();
        await using (var database = Open(connection))
        {
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            await new EfConversationTranscript<DemoContext>(
                database,
                database.Contexts,
                "demo",
                "document"
            ).AppendAsync(
                Guid.NewGuid(),
                "note",
                1,
                JsonSerializer.SerializeToElement(new { text = "scoped" }),
                DateTimeOffset.UtcNow,
                Token
            );
            await transaction.CommitAsync(Token);
        }

        await using var read = Open(connection);
        var entries = await new EfConversationTranscript<DemoContext>(
            read,
            read.Contexts,
            partition,
            conversation
        ).ReadAsync(cancellationToken: Token);
        Assert.Equal(Provider.DefaultCollationIgnoresCase ? 1 : 0, entries.Count);
    }

    private sealed class NoContexts : IDbContextFactory<DemoContext>
    {
        public DemoContext CreateDbContext() =>
            throw new InvalidOperationException("A refused append created a context.");
    }
}
