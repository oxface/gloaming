using System.Text.Json;
using Gloaming.EventSourcing.CounterStorage;
using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.EventSourcing.EventStoreBehaviour.Storage;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Gloaming.EventSourcing.Postgres.Tests.Storage;

// The shared append proofs, plus what only PostgreSQL has: the counter's jsonb payload column and
// the committed feed that reads payloads back from it.
public sealed class PostgresAppendTests(PostgreSqlFixture postgres)
    : AppendBehaviour(new PostgreSqlDatabase(postgres))
{
    private static readonly EventFeedLocation JournalFeed = new(
        "feed",
        Guid.Parse("e5030000-0000-0000-0000-0000000000f1")
    );

    [Fact]
    public async Task Payload_OnTheCounterMapping_IsStoredAsJsonb()
    {
        string connection = await SeedAsync();
        await using var database = new NpgsqlConnection(connection);
        await database.OpenAsync(Token);
        await using var command = new NpgsqlCommand(
            "SELECT DISTINCT pg_typeof(payload)::text FROM journal.facts",
            database
        );
        Assert.Equal("jsonb", await command.ExecuteScalarAsync(Token));
    }

    [Fact]
    public async Task Payloads_AtTheDepthAndSizeLimits_ProjectThroughTheCommittedFeed()
    {
        string connection = await SeedAsync();
        await InstallJournalFeedAsync(connection);
        string deepest = new string('[', 64) + "1" + new string(']', 64);
        // A string pad brings the payload to exactly the budget.
        int pad = PayloadBudget - 4;
        string largest = $"[\"{new string('x', pad)}\"]";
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
            // A compact string array renders as its own text.
            Assert.Equal(PayloadBudget, await size.ExecuteScalarAsync(Token));
        }

        await using var services = new ServiceCollection()
            .AddSingleton<Func<PropertyBuilder<JsonElement>, PropertyBuilder<JsonElement>>>(
                Provider.MapJson
            )
            .AddDbContext<StorageDbContext>(options => options.UseNpgsql(connection))
            .BuildServiceProvider();
        var runner = new ProjectionRunner<StorageDbContext>(
            services.GetRequiredService<IServiceScopeFactory>(),
            new PostgresEventFeed(JournalFeed)
        );
        var seen = new List<FeedEvent>();
        var projection = new Collecting(seen);
        // The documented headroom covers a full payload plus the supplied envelope's columns.
        var limits = new FeedLimits(1, 2 * PayloadBudget);
        var generation = new ProjectionGeneration("admission", "v1", "admission-v1");
        ProjectionTurnResult turn;
        do
        {
            turn = await runner.ProjectNextAsync(generation, projection, limits, Token);
            Assert.True(turn.Status is ProjectionTurnStatus.Applied or ProjectionTurnStatus.NoWork);
        } while (turn.Status == ProjectionTurnStatus.Applied);

        var counter = seen.Where(item => item.StreamKey[0].GetGuid() == DemoData.CounterId)
            .ToArray();
        Assert.Equal([1L, 2L, 3L, 4L], counter.Select(item => item.Version));
        var retained = counter[2].Envelope.GetProperty("payload");
        for (int index = 0; index < 64; index++)
            retained = Assert.Single(retained.EnumerateArray());

        Assert.Equal(1, retained.GetInt32());
        var largePayload = counter[3].Envelope.GetProperty("payload");
        Assert.Equal(pad, Assert.Single(largePayload.EnumerateArray()).GetString()!.Length);
    }

    private static async Task InstallJournalFeedAsync(string connection)
    {
        await using var session = new NpgsqlConnection(connection);
        await session.OpenAsync(Token);
        await using var transaction = await session.BeginTransactionAsync(Token);
        string sql =
            "CREATE SCHEMA feed;\n"
            + PostgresEventFeedSchema.CreateFeedSql(
                JournalFeed,
                [
                    new(
                        "facts",
                        "journal",
                        "facts",
                        [
                            new("event_id", EventFeedColumnType.Uuid),
                            new("stream_id", EventFeedColumnType.Uuid),
                            new("stream_version", EventFeedColumnType.WholeNumber),
                            new("event_name", EventFeedColumnType.Text),
                            new("schema_version", EventFeedColumnType.WholeNumber),
                            new("recorded_at", EventFeedColumnType.Timestamp),
                            new("payload", EventFeedColumnType.Json),
                        ],
                        ["stream_id"],
                        "stream_version",
                        ["event_id"]
                    ),
                ]
            );
        await using var command = new NpgsqlCommand(sql, session, transaction);
        await command.ExecuteNonQueryAsync(Token);
        await transaction.CommitAsync(Token);
    }

    private sealed class Collecting(List<FeedEvent> seen) : IProjection<StorageDbContext>
    {
        public Task ApplyAsync(
            StorageDbContext database,
            string generation,
            FeedPage page,
            CancellationToken cancellationToken
        )
        {
            seen.AddRange(page.Events);
            return Task.CompletedTask;
        }
    }
}
