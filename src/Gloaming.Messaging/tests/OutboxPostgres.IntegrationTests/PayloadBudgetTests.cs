using System.Text.Json;
using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using static Gloaming.Messaging.Tests.OutboxProof;

namespace Gloaming.Messaging.Tests;

[Collection("Messaging PostgreSQL")]
public sealed class PayloadBudgetTests(PostgreSqlFixture postgres)
{
    // The documented operator query for rows retained before admission had a size budget.
    private const string OverBudget =
        "SELECT message_id FROM messages.pending WHERE octet_length(payload::text) > 1048576";

    [Fact]
    public async Task CompactExponentsBeyondTheBudgetAreRejectedBeforeStaging()
    {
        string connection = await DatabaseAsync(postgres);
        await using (var writer = Context(connection))
        {
            await using var transaction = await writer.Database.BeginTransactionAsync(Token);
            // Nine 131,001-digit renderings exceed 1 MiB although the raw text is tiny.
            Assert.ThrowsAny<JsonException>(() => Exponents(9));
            await writer.SaveChangesAsync(Token);
            await transaction.CommitAsync(Token);
        }
        await using (var read = Context(connection))
            Assert.Empty(await read.Set<OutboxMessageRecord>().ToArrayAsync(Token));

        var message = await EnqueueAsync(connection, Exponents(8));
        Assert.Equal(1_048_024, await LengthAsync(connection));
        var publisher = new RecordingPublisher();
        await using var dispatcher = Context(connection);
        Assert.Equal(
            OutboxDispatchResult.Published,
            await Dispatcher(dispatcher, publisher).DispatchNextAsync(Token)
        );
        var delivered = Assert.Single(publisher.Messages);
        Assert.Equal(message.MessageId, delivered.MessageId);
        // Dispatch reads exactly the positional rendering that admission counted.
        Assert.Equal(1_048_024, delivered.Payload.GetRawText().Length);
    }

    [Fact]
    public async Task RowsRetainedBeyondTheBudgetStillDispatchAndAreDiscoverable()
    {
        string connection = await DatabaseAsync(postgres);
        var message = await EnqueueAsync(connection);
        // Simulate a row staged before the budget existed.
        string payload = "[" + string.Join(",", Enumerable.Repeat("1e131000", 9)) + "]";
        await SqlAsync(connection, $"UPDATE messages.pending SET payload = '{payload}'::jsonb");
        await using (var database = new NpgsqlConnection(connection))
        {
            await database.OpenAsync(Token);
            await using var command = new NpgsqlCommand(OverBudget, database);
            Assert.Equal(message.MessageId, await command.ExecuteScalarAsync(Token));
        }

        var publisher = new RecordingPublisher();
        await using var dispatcher = Context(connection);
        Assert.Equal(
            OutboxDispatchResult.Published,
            await Dispatcher(dispatcher, publisher).DispatchNextAsync(Token)
        );
        Assert.Equal(message.MessageId, Assert.Single(publisher.Messages).MessageId);
    }

    private static OutgoingMessage Exponents(int count)
    {
        string json = "[" + string.Join(",", Enumerable.Repeat("1e131000", count)) + "]";
        using var document = JsonDocument.Parse(json);
        return new(Guid.NewGuid(), "exports", "exports.render", 1, document.RootElement);
    }

    private static async Task<int> LengthAsync(string connection)
    {
        await using var database = new NpgsqlConnection(connection);
        await database.OpenAsync(Token);
        await using var command = new NpgsqlCommand(
            "SELECT octet_length(payload::text) FROM messages.pending",
            database
        );
        return (int)(await command.ExecuteScalarAsync(Token))!;
    }
}
