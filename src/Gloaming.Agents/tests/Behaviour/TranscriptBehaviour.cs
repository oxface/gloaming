using System.Data.Common;
using System.Text.Json;
using Gloaming.Conversations.EntityFrameworkCore;
using Gloaming.Samples.AgentPersistenceDemo;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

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
            var store = Transcript(database);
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
            var store = Transcript(database);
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
        Assert.Equal(2, (await Transcript(fresh).ReadAsync(cancellationToken: Token)).Count);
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
            appended = await Transcript(database)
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
        var stored = Assert.Single(await Transcript(fresh).ReadAsync(cancellationToken: Token));
        foreach (var value in new[] { appended.OccurredAt, stored.OccurredAt })
        {
            Assert.Equal(TimeSpan.Zero, value.Offset);
            Assert.Equal(occurredAt.UtcDateTime, value.UtcDateTime);
        }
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

    [Fact]
    public async Task BackwardPages_FromTheEndToTheStart_CoverEachEntryOnceInAscendingOrder()
    {
        var connection = await DatabaseAsync();
        await StoreAsync(connection, 1, 5);
        await using var database = Open(connection);
        var transcript = Transcript(database);

        var latest = await transcript.ReadBeforeAsync(maxCount: 2, cancellationToken: Token);
        var middle = await transcript.ReadBeforeAsync(latest[0].Sequence, 2, Token);
        var first = await transcript.ReadBeforeAsync(middle[0].Sequence, 2, Token);

        Assert.Equal([4L, 5L], latest.Select(x => x.Sequence));
        Assert.Equal([2L, 3L], middle.Select(x => x.Sequence));
        Assert.Equal([1L], first.Select(x => x.Sequence));
        Assert.Empty(await transcript.ReadBeforeAsync(first[0].Sequence, 2, Token));
        Assert.Empty(database.ChangeTracker.Entries());
    }

    [Fact]
    public async Task BackwardPage_OfAnEmptyConversation_IsEmpty()
    {
        await using var database = Open(await DatabaseAsync());

        Assert.Empty(await Transcript(database).ReadBeforeAsync(cancellationToken: Token));
    }

    [Fact]
    public async Task BackwardPage_AfterAnAppendSinceTheLastPage_IsUnchanged()
    {
        var connection = await DatabaseAsync();
        await StoreAsync(connection, 1, 4);
        await using var database = Open(connection);
        var transcript = Transcript(database);
        var latest = await transcript.ReadBeforeAsync(maxCount: 2, cancellationToken: Token);

        await StoreAsync(connection, 5, 1);

        var earlier = await transcript.ReadBeforeAsync(latest[0].Sequence, 2, Token);
        Assert.Equal([1L, 2L], earlier.Select(x => x.Sequence));
    }

    [Fact]
    public async Task Read_BesideAnotherPartitionAndConversation_ReturnsOnlyItsOwnEntries()
    {
        var connection = await DatabaseAsync();
        await StoreAsync(connection, 1, 2);
        await StoreAsync(connection, 1, 3, partition: "foreign");
        await StoreAsync(connection, 1, 3, conversation: "other");
        await using var database = Open(connection);
        var transcript = Transcript(database);

        var page = await transcript.ReadBeforeAsync(cancellationToken: Token);
        var all = await transcript.ReadAllAsync(Token).ToArrayAsync(Token);

        foreach (var entries in new[] { page, all })
        {
            Assert.Equal([1L, 2L], entries.Select(x => x.Sequence));
            Assert.All(entries, x => Assert.Equal("demo", x.PartitionKey));
            Assert.All(entries, x => Assert.Equal("document", x.ConversationKey));
        }
    }

    // A page has 100 entries.
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(100)]
    [InlineData(200)]
    [InlineData(201)]
    public async Task WholeConversation_OfAnyLength_IsReadInAscendingOrder(int count)
    {
        var connection = await DatabaseAsync();
        await StoreAsync(connection, 1, count);
        await using var database = Open(connection);

        var entries = await Transcript(database).ReadAllAsync(Token).ToArrayAsync(Token);

        Assert.Equal(
            Enumerable.Range(1, count).Select(x => (long)x),
            entries.Select(x => x.Sequence)
        );
        Assert.Empty(database.ChangeTracker.Entries());
    }

    [Fact]
    public async Task WholeConversation_WithAnEntryCommittedWhileTheLastOneIsHandled_ReturnsThatEntryToo()
    {
        var connection = await DatabaseAsync();
        await StoreAsync(connection, 1, 2);
        await using var database = Open(connection);
        List<long> read = [];

        await foreach (var entry in Transcript(database).ReadAllAsync(Token))
        {
            read.Add(entry.Sequence);
            if (entry.Sequence == 2)
                await StoreAsync(connection, 3, 1);
        }

        Assert.Equal([1L, 2L, 3L], read);
    }

    [Fact]
    public async Task WholeConversation_WhileItsEntriesAreHandled_KeepsNoReaderOpen()
    {
        var connection = await DatabaseAsync();
        await StoreAsync(connection, 1, 101);
        var readers = new OpenReaders();
        await using var database = new DemoContext(Options(connection, readers));

        await foreach (var entry in Transcript(database).ReadAllAsync(Token))
        {
            Assert.Equal(0, readers.Count);
            Assert.Equal(101, await CountAsync(database, "entry"));
            // The first entry of the second page.
            if (entry.Sequence == 101)
                break;
        }

        Assert.Equal(0, readers.Count);
        Assert.True(readers.Opened > 2);
    }

    public static TheoryData<string, bool> Cancellations { get; } =
        new MatrixTheoryData<string, bool>(
            ["within a page", "between pages", "during a query"],
            [false, true]
        );

    // The caller can give the token to the method or to the enumeration, and gets that one back.
    [Theory]
    [MemberData(nameof(Cancellations))]
    public async Task WholeConversation_CancelledWhileItIsRead_ThrowsTheCancellationOfThatToken(
        string moment,
        bool byTheEnumeration
    )
    {
        var connection = await DatabaseAsync();
        await StoreAsync(connection, 1, 200);
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
        using var other = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var second = new CancelTheSecondQuery(moment == "during a query" ? caller : null);
        await using var database = new DemoContext(Options(connection, second));
        var (call, enumeration) = byTheEnumeration ? (other, caller) : (caller, other);
        long cancelAt = moment switch
        {
            "within a page" => 1,
            "between pages" => 100,
            _ => 0,
        };
        long last = 0;

        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            var entries = Transcript(database).ReadAllAsync(call.Token);
            await foreach (var entry in entries.WithCancellation(enumeration.Token))
            {
                last = entry.Sequence;
                if (last == cancelAt)
                    await caller.CancelAsync();
            }
        });

        Assert.Equal(caller.Token, cancelled.CancellationToken);
        Assert.Equal(moment == "within a page" ? 1 : 100, last);
    }

    // Keys that differ from demo and document only in case.
    public static TheoryData<string, string> OtherSpellings =>
        new() { { "demo", "DOCUMENT" }, { "DEMO", "document" } };

    // Reads the one entry of demo and document by other keys. The stores scope their reads with key
    // comparisons that the database evaluates, so what an opaque key matches is a fact of the
    // database.
    protected async Task<IReadOnlyList<ConversationEntry>> EntryReadByAsync(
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
        return await new EfConversationTranscript<DemoContext>(
            read,
            read.Contexts,
            partition,
            conversation
        ).ReadAsync(cancellationToken: Token);
    }

    // Stores entries with the given sequences in one save.
    private async Task StoreAsync(
        string connection,
        long firstSequence,
        int count,
        string partition = "demo",
        string conversation = "document"
    )
    {
        await using var database = Open(connection, partition);
        for (int i = 0; i < count; i++)
            database.Add(
                new ConversationEntry
                {
                    PartitionKey = partition,
                    ConversationKey = conversation,
                    Id = Guid.NewGuid(),
                    Sequence = firstSequence + i,
                    Type = "message",
                    SchemaVersion = 1,
                    Payload = "1",
                    OccurredAt = DateTimeOffset.UnixEpoch,
                }
            );
        await database.SaveChangesAsync(Token);
    }

    private sealed class OpenReaders : DbCommandInterceptor
    {
        public int Opened { get; private set; }

        public int Count { get; private set; }

        public override ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command,
            CommandExecutedEventData eventData,
            DbDataReader result,
            CancellationToken cancellationToken = default
        )
        {
            Opened++;
            Count++;
            return ValueTask.FromResult(result);
        }

        public override InterceptionResult DataReaderDisposing(
            DbCommand command,
            DataReaderDisposingEventData eventData,
            InterceptionResult result
        )
        {
            Count--;
            return result;
        }
    }

    // Cancels the caller, if one is given, as the second query is sent.
    private sealed class CancelTheSecondQuery(CancellationTokenSource? caller)
        : DbCommandInterceptor
    {
        private int _queries;

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            _queries++;
            if (_queries == 2 && caller is not null)
                await caller.CancelAsync();
            return result;
        }
    }

    private sealed class NoContexts : IDbContextFactory<DemoContext>
    {
        public DemoContext CreateDbContext() =>
            throw new InvalidOperationException("A refused append created a context.");
    }
}
