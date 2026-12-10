using System.Text.Json;
using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using static Gloaming.Messaging.InboxTests.InboxProof;

namespace Gloaming.Messaging.InboxTests;

// Inbox intake casts the payload to jsonb and binds envelope text to text columns. Values the
// server cannot store are rejected at construction, before intake, so they never surface as a
// storage failure that a receiver would retry or that would stop its intake loop.
public sealed class StorabilityTests(PostgreSqlFixture fixture)
{
    private const string Parent = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01";

    [Fact]
    public async Task NumbersAtTheNumericLimitsAreRetainedAsTheServerRendersThem()
    {
        string connection = await DatabaseAsync(fixture);
        await using var provider = Provider(connection);
        string[] limits =
        [
            "1e131071",
            "-1e-16383",
            "0.1e131072",
            "1.5e-16382",
            "0e-16383",
            "0e1073741823",
        ];
        int[] rendered = [131_072, 16_386, 131_072, 16_385, 16_385, 1];

        Assert.Equal(
            InboxReceiveResult.Queued,
            await ReceiveAsync(provider, Message(json: $"[{string.Join(",", limits)}]"))
        );
        for (int index = 0; index < limits.Length; index++)
            Assert.Equal(
                rendered[index],
                await ScalarAsync<int>(connection, $"length((payload -> {index})::text)")
            );
        Assert.Equal(InboxProcessingResult.Processed, await ProcessAsync(provider));
    }

    [Theory]
    [InlineData("[1e131072]")]
    [InlineData("[-10e131071]")]
    [InlineData("[1e-16384]")]
    [InlineData("[0e-16384]")]
    [InlineData("[1.5e-16383]")]
    [InlineData("[0e1073741824]")]
    [InlineData("{\"note\":\"\\u0000\"}")]
    [InlineData("{\"\\u0000\":1}")]
    [InlineData("[\"\\ud800\"]")]
    [InlineData("[\"\\udc00\\ud800\"]")]
    public async Task PayloadsJsonbCannotStoreAreRejectedBeforeIntakeAndLaterDeliveryIsRetained(
        string json
    )
    {
        string connection = await DatabaseAsync(fixture);
        await using var provider = Provider(connection);
        // The server itself refuses this payload, so a retained receipt could never exist.
        await Assert.ThrowsAsync<PostgresException>(() =>
            ScalarAsync<string>(connection, "CAST(@value AS jsonb)::text", json)
        );

        Assert.ThrowsAny<JsonException>(() => Message(json: json));

        var later = Message(json: "{\"value\":2}");
        Assert.Equal(InboxReceiveResult.Queued, await ReceiveAsync(provider, later));
        await using (var read = Context(connection))
            Assert.Equal(
                later.MessageId,
                (await read.Set<InboxMessageRecord>().SingleAsync(Token)).MessageId
            );
        Assert.Equal(InboxProcessingResult.Processed, await ProcessAsync(provider));
    }

    [Theory]
    [InlineData("producerKey")]
    [InlineData("messageName")]
    [InlineData("tenantKey")]
    [InlineData("correlationId")]
    [InlineData("causationId")]
    public async Task IdentityTextContainingNulIsRejectedBeforeIntake(string field)
    {
        string connection = await DatabaseAsync(fixture);
        await using var provider = Provider(connection);
        await Assert.ThrowsAsync<PostgresException>(() =>
            ScalarAsync<string>(connection, "CAST(@value AS text)", "a\0b")
        );

        var rejection = Assert.Throws<ArgumentException>(() =>
            Envelope(
                producer: field == "producerKey" ? "exp\0orts" : "exports",
                name: field == "messageName" ? "exports.render\0" : "exports.render",
                tenant: field == "tenantKey" ? "al\0pha" : "alpha",
                correlation: field == "correlationId" ? "\0" : "conversation",
                causation: field == "causationId" ? "parent\0" : "parent"
            )
        );
        Assert.Equal(field, rejection.ParamName);

        Assert.Equal(InboxReceiveResult.Queued, await ReceiveAsync(provider, Envelope()));
        Assert.Equal(InboxProcessingResult.Processed, await ProcessAsync(provider));
    }

    [Theory]
    [InlineData("00-0af7651916cd43dd8448eb211c80319c\0b7ad6b7169203331-01", "vendor=value")]
    [InlineData("\0", "vendor=value")]
    [InlineData("malformed", "vendor=value")]
    [InlineData(Parent, "vendor=\0")]
    [InlineData(Parent, "vendor=line\nbreak")]
    public async Task UnusableTraceContextIsOmittedAndTheDeliveryCommits(
        string parent,
        string state
    )
    {
        string connection = await DatabaseAsync(fixture);
        var handled = new List<IncomingMessage>();
        await using var provider = Provider(
            connection,
            new HandlerScenario
            {
                OnHandle = (database, message, _) =>
                {
                    handled.Add(message);
                    database.Add(new HandledItem { Id = message.MessageId, Value = 7 });
                    return Task.CompletedTask;
                },
            }
        );
        var message = Envelope(parent: parent, state: state);

        Assert.Equal(InboxReceiveResult.Queued, await ReceiveAsync(provider, message));
        await using (var read = Context(connection))
        {
            var row = await read.Set<InboxMessageRecord>().SingleAsync(Token);
            Assert.Equal(message.MessageId, row.MessageId);
            Assert.Equal(parent == Parent ? Parent : null, row.TraceParent);
            Assert.Null(row.TraceState);
        }
        Assert.Equal(InboxProcessingResult.Processed, await ProcessAsync(provider));
        await using (var read = Context(connection))
            Assert.Single(await read.Set<HandledItem>().ToArrayAsync(Token));
        Assert.Equal(message.MessageId, Assert.Single(handled).MessageId);
    }

    [Fact]
    public async Task ValidTraceContextRoundTripsThroughIntakeAndProcessing()
    {
        string connection = await DatabaseAsync(fixture);
        const string state = "congo=t61rcWkgMzE,\trojo=00f067aa0ba902b7";
        var handled = new List<IncomingMessage>();
        await using var provider = Provider(
            connection,
            new HandlerScenario
            {
                OnHandle = (database, message, _) =>
                {
                    handled.Add(message);
                    database.Add(new HandledItem { Id = message.MessageId, Value = 7 });
                    return Task.CompletedTask;
                },
            }
        );

        Assert.Equal(
            InboxReceiveResult.Queued,
            await ReceiveAsync(provider, Envelope(parent: Parent, state: state))
        );
        await using (var read = Context(connection))
        {
            var row = await read.Set<InboxMessageRecord>().SingleAsync(Token);
            Assert.Equal(Parent, row.TraceParent);
            Assert.Equal(state, row.TraceState);
        }
        Assert.Equal(InboxProcessingResult.Processed, await ProcessAsync(provider));
        var processed = Assert.Single(handled);
        Assert.Equal(Parent, processed.TraceParent);
        Assert.Equal(state, processed.TraceState);
    }

    [Fact]
    public async Task AStorageFaultOnTheTraceColumnsStillPropagatesWithoutRetainingTheDelivery()
    {
        string connection = await DatabaseAsync(fixture);
        await using var provider = Provider(connection);
        // A deployment-owned constraint stands in for a real server-side storage failure.
        await SqlAsync(
            connection,
            "ALTER TABLE receiver.inbox ADD CONSTRAINT trace_fault CHECK (trace_state <> 'vendor=fault')"
        );

        var failure = await Assert.ThrowsAsync<PostgresException>(() =>
            ReceiveAsync(provider, Envelope(parent: Parent, state: "vendor=fault"))
        );
        Assert.Equal(PostgresErrorCodes.CheckViolation, failure.SqlState);
        await using (var read = Context(connection))
            Assert.Empty(await read.Set<InboxMessageRecord>().ToArrayAsync(Token));

        Assert.Equal(
            InboxReceiveResult.Queued,
            await ReceiveAsync(provider, Envelope(parent: Parent, state: "vendor=ok"))
        );
    }

    private static IncomingMessage Envelope(
        string producer = "exports",
        string name = "exports.render",
        string tenant = "alpha",
        string correlation = "conversation",
        string causation = "parent",
        string? parent = null,
        string? state = null
    )
    {
        using var document = JsonDocument.Parse("{\"value\":1}");
        return new(
            Guid.NewGuid(),
            producer,
            name,
            1,
            document.RootElement,
            tenant,
            correlation,
            causation,
            parent,
            state
        );
    }

    private static async Task<T> ScalarAsync<T>(
        string connection,
        string expression,
        string? value = null
    )
    {
        await using var database = new NpgsqlConnection(connection);
        await database.OpenAsync(Token);
        await using var command = new NpgsqlCommand(
            value is null ? $"SELECT {expression} FROM receiver.inbox" : $"SELECT {expression}",
            database
        );
        if (value is not null)
            command.Parameters.AddWithValue("value", value);
        return (T)(await command.ExecuteScalarAsync(Token))!;
    }
}
