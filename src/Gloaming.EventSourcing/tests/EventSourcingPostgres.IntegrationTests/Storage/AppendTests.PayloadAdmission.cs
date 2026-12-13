using System.Text.Json;
using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.EventSourcing.EntityFrameworkCore.Postgres;
using Gloaming.Samples.EventStorageDemo;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Gloaming.EventSourcing.Postgres.IntegrationTests.Storage;

public sealed partial class AppendTests
{
    private const int PayloadBudget = 1_048_576;

    // Each 1e131000 renders as 131,001 jsonb digits, within PostgreSQL's numeric range.
    private const string ExpandedNumber = "1e131000";

    private static readonly EventFeedLocation JournalFeed = new(
        "feed",
        Guid.Parse("e5030000-0000-0000-0000-0000000000f1")
    );

    [Theory]
    // One container deeper than the feed can unwrap from its whole-row capture.
    [InlineData("deep")]
    // One canonical byte over the budget.
    [InlineData("long")]
    // Compact input whose jsonb rendering exceeds the budget.
    [InlineData("expanded")]
    // A name repeated after unescaping, of which JSONB would keep only the last value.
    [InlineData("repeated")]
    public async Task AppendRejectsPayloadsTheFeedCannotReadBackBeforeTrackingTheBatch(string shape)
    {
        string json = shape switch
        {
            "deep" => new string('[', 65) + "1" + new string(']', 65),
            "long" => $"[\"{new string('x', PayloadBudget - 3)}\"]",
            "repeated" => """{"x":1,"\u0078":2}""",
            _ => "[" + string.Join(",", Enumerable.Repeat(ExpandedNumber, 9)) + "]",
        };
        string connection = await SeedAsync();
        await using var database = Database(connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        // The consumer's own parser accepts the value; admission still applies the retained bound.
        using var payload = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 128 });
        var store = new AmountStore(
            database,
            new CounterClock(),
            records: new TestRecordAdapter(secondPayload: payload.RootElement)
        );
        var aggregate = (
            await store.GetForWritingAsync(DemoData.CounterId, cancellationToken: Token)
        )!;
        aggregate.Facts = [new(1), new(2)];
        aggregate.Version += aggregate.Facts.Length;

        var failure = await Assert.ThrowsAnyAsync<JsonException>(() =>
            store.AppendAsync(aggregate, Token)
        );
        if (shape == "repeated")
            Assert.Equal(
                "The event payload repeats a property name within one object, and PostgreSQL JSONB keeps only the last one.",
                failure.Message
            );
        Assert.Empty(database.ChangeTracker.Entries());
        await database.SaveChangesAsync(Token);
        await transaction.CommitAsync(Token);
        await AssertCounterAsync(connection, 2, 17);
    }

    [Fact]
    public async Task AppendAdmitsNamesThatDifferInCaseOrRepeatOnlyAcrossObjects()
    {
        string connection = await SeedAsync();
        using var payload = JsonDocument.Parse("""{"a":1,"A":2,"o":[{"x":1},{"x":2}]}""");
        await using (var write = Database(connection))
        {
            await using var transaction = await write.Database.BeginTransactionAsync(Token);
            var store = new AmountStore(
                write,
                new CounterClock(),
                records: new TestRecordAdapter(secondPayload: payload.RootElement)
            );
            var aggregate = (
                await store.GetForWritingAsync(DemoData.CounterId, cancellationToken: Token)
            )!;
            aggregate.Facts = [new(1), new(2)];
            aggregate.Version += aggregate.Facts.Length;
            await store.AppendAsync(aggregate, Token);
            await write.SaveChangesAsync(Token);
            await transaction.CommitAsync(Token);
        }

        await using var read = Database(connection);
        var stored = await read.Events.SingleAsync(
            row => row.StreamId == DemoData.CounterId && row.StreamVersion == 4,
            Token
        );
        Assert.True(JsonElement.DeepEquals(payload.RootElement, stored.Payload));
    }

    [Fact]
    public async Task PayloadsAdmittedAtTheDepthAndSizeBoundsProjectThroughTheCommittedFeed()
    {
        string connection = await SeedAsync();
        await InstallJournalFeedAsync(connection);
        string deepest = new string('[', 64) + "1" + new string(']', 64);
        // Eight expanded numbers plus a string pad render to exactly the budget.
        int pad = PayloadBudget - 2 - (8 * 131_001) - (8 * 2) - 2;
        string largest =
            "["
            + string.Join(",", Enumerable.Repeat(ExpandedNumber, 8))
            + $",\"{new string('x', pad)}\"]";
        using var deep = JsonDocument.Parse(deepest);
        using var large = JsonDocument.Parse(largest);
        await using (var write = Database(connection))
        {
            await using var transaction = await write.Database.BeginTransactionAsync(Token);
            var store = new AmountStore(
                write,
                new CounterClock(),
                records: new TestRecordAdapter(
                    payload: deep.RootElement,
                    secondPayload: large.RootElement
                )
            );
            var aggregate = (
                await store.GetForWritingAsync(DemoData.CounterId, cancellationToken: Token)
            )!;
            aggregate.Facts = [new(1), new(2)];
            aggregate.Version += aggregate.Facts.Length;
            await store.AppendAsync(aggregate, Token);
            await write.SaveChangesAsync(Token);
            await transaction.CommitAsync(Token);
        }

        await using (var session = new NpgsqlConnection(connection))
        {
            await session.OpenAsync(Token);
            await using var size = new NpgsqlCommand(
                "SELECT octet_length(payload::text) FROM journal.facts WHERE stream_id = @id AND stream_version = 4",
                session
            );
            size.Parameters.AddWithValue("id", DemoData.CounterId);
            // The admission count matches PostgreSQL's own rendering at the boundary.
            Assert.Equal(PayloadBudget, await size.ExecuteScalarAsync(Token));
        }

        await using var services = new ServiceCollection()
            .AddDbContext<StorageDbContext>(options => options.UseNpgsql(connection))
            .BuildServiceProvider();
        var feed = new PostgresEventFeed<StorageDbContext>(
            services.GetRequiredService<IServiceScopeFactory>(),
            JournalFeed
        );
        var seen = new List<FeedEvent>();
        var projection = new ProjectionGeneration<StorageDbContext>(
            "admission",
            "v1",
            "admission-v1",
            (_, _, page, _) =>
            {
                seen.AddRange(page.Events);
                return Task.CompletedTask;
            }
        );
        // The documented headroom covers a full payload plus the supplied envelope's columns.
        var limits = new FeedLimits(1, 2 * PayloadBudget);
        ProjectionResult turn;
        do
        {
            turn = await feed.ProjectNextAsync(projection, limits, Token);
            Assert.True(turn.Status is ProjectionStatus.Applied or ProjectionStatus.NoWork);
        } while (turn.Status == ProjectionStatus.Applied);

        var counter = seen.Where(item => item.StreamKey[0].GetGuid() == DemoData.CounterId)
            .ToArray();
        Assert.Equal([1L, 2L, 3L, 4L], counter.Select(item => item.Version));
        var retained = counter[2].Envelope.GetProperty("payload");
        for (int index = 0; index < 64; index++)
            retained = Assert.Single(retained.EnumerateArray());

        Assert.Equal(1, retained.GetInt32());
        var largePayload = counter[3].Envelope.GetProperty("payload");
        Assert.Equal(9, largePayload.GetArrayLength());
        Assert.Equal(pad, largePayload[8].GetString()!.Length);
    }

    private static async Task InstallJournalFeedAsync(string connection)
    {
        await using var session = new NpgsqlConnection(connection);
        await session.OpenAsync(Token);
        await using var transaction = await session.BeginTransactionAsync(Token);
        string sql =
            "CREATE SCHEMA feed;\n"
            + EventFeedInstallation.Create(
                JournalFeed,
                [new("facts", "journal", "facts", ["stream_id"], "stream_version", ["event_id"])]
            );
        await using var command = new NpgsqlCommand(sql, session, transaction);
        await command.ExecuteNonQueryAsync(Token);
        await transaction.CommitAsync(Token);
    }
}
