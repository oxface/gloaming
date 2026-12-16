using System.Text.Json;
using Gloaming.EventSourcing.CounterStorage;
using Gloaming.EventSourcing.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.EventSourcing.TestSupport.Storage;

public abstract partial class AppendTests
{
    protected const int PayloadBudget = 1_048_576;

    // Each 1e131000 renders as 131,001 jsonb digits, within PostgreSQL's numeric range.
    protected const string ExpandedNumber = "1e131000";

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
}
