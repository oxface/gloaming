using System.Text;
using System.Text.Json;
using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using static Gloaming.Messaging.InboxTests.InboxProof;

namespace Gloaming.Messaging.InboxTests;

public sealed class PayloadBudgetTests(PostgreSqlFixture fixture)
{
    private const int Budget = 1_048_576;

    // The documented operator query for rows retained before admission had a size budget.
    private const string OverBudget =
        "SELECT message_id FROM receiver.inbox WHERE octet_length(payload::text) > 1048576";

    // Raw JSON and its PostgreSQL jsonb text rendering, which admission counts.
    private static readonly (string Raw, string Rendered)[] Renderings =
    [
        ("1.50", "1.50"),
        ("1.5e-3", "0.0015"),
        ("100e-2", "1.00"),
        ("-0.0", "0.0"),
        ("-12.5E+2", "-1250"),
        ("0e5", "0"),
        ("0e-5", "0.00000"),
        ("-0", "0"),
        ("12345678901234567890", "12345678901234567890"),
        ("1E2", "100"),
        ("0.001", "0.001"),
        ("123.4e-1", "12.34"),
        ("1e131000", "1" + new string('0', 131000)),
        ("\"\\u00e9\\n\\/\\u0001\\\"\\\\\"", "\"é\\n/\\u0001\\\"\\\\\""),
        ("\"\\ud83d\\ude00\"", "\"😀\""),
        ("\"é\"", "\"é\""),
        ("{\"b\" : 1,\"a\":[ true , false,null ] }", "{\"a\": [true, false, null], \"b\": 1}"),
        ("{ }", "{}"),
        ("[ ]", "[]"),
    ];

    [Fact]
    public async Task AdmissionCountsTheJsonbRenderingThatIntakeRetainsAndProcessingReads()
    {
        string connection = await DatabaseAsync(fixture);
        await using var provider = Provider(connection);
        int rendered = Renderings.Sum(sample => Encoding.UTF8.GetByteCount(sample.Rendered));
        // [r1, r2, ..., rN, "pad"]: brackets, N separators, quoted padding.
        int pad = Budget - rendered - 2 - 2 * Renderings.Length - 2;
        Assert.ThrowsAny<JsonException>(() => Message(json: Payload(pad + 1)));
        var message = Message(json: Payload(pad));

        Assert.Equal(InboxReceiveResult.Queued, await ReceiveAsync(provider, message));
        Assert.Equal(Budget, await ScalarAsync<int>(connection, "octet_length(payload::text)"));
        for (int index = 0; index < Renderings.Length; index++)
            Assert.Equal(
                Renderings[index].Rendered,
                await ScalarAsync<string>(connection, $"(payload -> {index})::text")
            );
        Assert.Equal(InboxProcessingResult.Processed, await ProcessAsync(provider));
    }

    [Fact]
    public async Task CompactExponentsBeyondTheBudgetAreRejectedBeforeIntake()
    {
        string connection = await DatabaseAsync(fixture);
        await using var provider = Provider(connection);
        await using (var database = Context(connection))
        {
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            // Nine 131,001-digit renderings exceed 1 MiB although the raw text is tiny.
            Assert.ThrowsAny<JsonException>(() => Message(json: Exponents(9)));
            await transaction.CommitAsync(Token);
        }
        await using (var read = Context(connection))
            Assert.Empty(await read.Set<InboxMessageRecord>().ToArrayAsync(Token));

        Assert.Equal(
            InboxReceiveResult.Queued,
            await ReceiveAsync(provider, Message(json: Exponents(8)))
        );
        Assert.Equal(1_048_024, await ScalarAsync<int>(connection, "octet_length(payload::text)"));
        Assert.Equal(InboxProcessingResult.Processed, await ProcessAsync(provider));
    }

    [Fact]
    public async Task RowsRetainedBeyondTheBudgetRemainProcessableAndDiscoverable()
    {
        string connection = await DatabaseAsync(fixture);
        await using var provider = Provider(connection);
        var message = Message();
        await ReceiveAsync(provider, message);
        // Simulate a row admitted before the budget existed.
        await SqlAsync(connection, $"UPDATE receiver.inbox SET payload = '{Exponents(9)}'::jsonb");

        Assert.Equal(
            message.MessageId,
            await ScalarAsync<Guid>(connection, OverBudget, query: true)
        );
        Assert.Equal(InboxProcessingResult.Processed, await ProcessAsync(provider));
        await using var fresh = Context(connection);
        Assert.Equal(
            message.MessageId,
            Assert.Single(await fresh.Set<HandledItem>().ToArrayAsync(Token)).Id
        );
    }

    private static string Payload(int pad) =>
        "["
        + string.Join(",", Renderings.Select(sample => sample.Raw))
        + ",\""
        + new string('x', pad)
        + "\"]";

    private static string Exponents(int count) =>
        "[" + string.Join(",", Enumerable.Repeat("1e131000", count)) + "]";

    private static async Task<T> ScalarAsync<T>(
        string connection,
        string expression,
        bool query = false
    )
    {
        await using var database = new NpgsqlConnection(connection);
        await database.OpenAsync(Token);
        await using var command = new NpgsqlCommand(
            query ? expression : $"SELECT {expression} FROM receiver.inbox",
            database
        );
        return (T)(await command.ExecuteScalarAsync(Token))!;
    }
}
