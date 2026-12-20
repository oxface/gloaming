using System.Text;
using System.Text.Json;
using Gloaming.Messaging.TestSupport;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using static Gloaming.Messaging.InboxPostgres.IntegrationTests.InboxProof;

namespace Gloaming.Messaging.InboxPostgres.IntegrationTests;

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
        // Each digit limit is reached within the expansion bound: positional form at most 32
        // characters longer than written.
        string[] limits =
        [
            "1" + new string('0', 131_040) + "e31",
            "-0." + new string('0', 16_350) + "1e-32",
            "0." + new string('0', 16_350) + "e-33",
            "0e1073741822",
            "1e35",
        ];
        int[] rendered = [131_072, 16_386, 16_385, 1, 36];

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

    // Each value below is one the server or the driver itself refuses, so a retained receipt
    // could never hold it; the envelope refuses it at construction, before intake. Which field
    // and which shape the text rule rejects is proven in Messaging.Tests' EnvelopeTextTests and
    // Gloaming.Json's TextAdmissionTests and StorabilityTests.
    [Fact]
    public async Task ValuesPostgresCannotStoreAreRefusedByTheServerAndAtConstruction()
    {
        string connection = await DatabaseAsync(fixture);
        await using var database = new NpgsqlConnection(connection);
        await database.OpenAsync(Token);

        foreach (
            string json in new[]
            {
                "[1e131072]",
                "[-10e131071]",
                "[1e-16384]",
                "[0e-16384]",
                "[1.5e-16383]",
                "[0e1073741824]",
                "{\"note\":\"\\u0000\"}",
                "{\"\\u0000\":1}",
                "[\"\\ud800\"]",
                "[\"\\udc00\\ud800\"]",
            }
        )
        {
            await Assert.ThrowsAsync<PostgresException>(() => CastAsync(database, "jsonb", json));
            Assert.ThrowsAny<JsonException>(() => Message(json: json));
        }

        await Assert.ThrowsAsync<PostgresException>(() => CastAsync(database, "text", "a\0b"));
        Assert.Equal(
            "tenantKey",
            Assert.Throws<ArgumentException>(() => Envelope(tenant: "al\0pha")).ParamName
        );

        // Npgsql writes text parameters as strict UTF-8, which cannot encode an unpaired
        // surrogate; Npgsql 11 wraps the encoder failure in its parameter-binding exception.
        foreach (string unpaired in new[] { "ab\ud800cd", "ab\udc00cd", "ab\udc00\ud800cd" })
        {
            var unsendable = await Assert.ThrowsAsync<InvalidCastException>(() =>
                CastAsync(database, "text", unpaired)
            );
            Assert.IsType<EncoderFallbackException>(unsendable.InnerException);
            Assert.Equal(
                "tenantKey",
                Assert.Throws<ArgumentException>(() => Envelope(tenant: unpaired)).ParamName
            );
        }
    }

    private static async Task CastAsync(NpgsqlConnection database, string type, string value)
    {
        await using var command = new NpgsqlCommand(
            $"SELECT CAST(@value AS {type})::text",
            database
        );
        command.Parameters.AddWithValue("value", value);
        await command.ExecuteScalarAsync(Token);
    }

    [Fact]
    public async Task IdentityTextWithSurrogatePairsRoundTripsThroughIntakeAndProcessing()
    {
        string connection = await DatabaseAsync(fixture);
        // U+1F600 and U+10FFFF, with a pair at each end of the value.
        const string paired = "\ud83d\ude00a\udbff\udfffb\ud83d\ude00";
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
        var message = Envelope(
            producer: paired,
            name: "exports.render",
            tenant: paired,
            correlation: paired,
            causation: paired
        );

        Assert.Equal(InboxReceiveResult.Queued, await ReceiveAsync(provider, message));
        await using (var read = Context(connection))
        {
            var row = await read.Set<InboxRow>().SingleAsync(Token);
            Assert.Equal(paired, row.ProducerKey);
            Assert.Equal(paired, row.TenantKey);
            Assert.Equal(paired, row.CorrelationId);
            Assert.Equal(paired, row.CausationId);
        }
        // The server stores four-byte UTF-8 sequences, not CESU-8 or replacement characters.
        Assert.Equal(
            "f09f9880" + "61" + "f48fbfbf" + "62" + "f09f9880",
            await ScalarAsync<string>(connection, "encode(convert_to(producer_key, 'UTF8'), 'hex')")
        );
        Assert.Equal(InboxProcessingResult.Processed, await ProcessAsync(provider));
        var processed = Assert.Single(handled);
        Assert.Equal(paired, processed.ProducerKey);
        Assert.Equal(paired, processed.TenantKey);
        Assert.Equal(paired, processed.CorrelationId);
        Assert.Equal(paired, processed.CausationId);
    }

    // The widest admitted text: 256 code units of three-byte UTF-8, 768 bytes per field, in the
    // primary key as well as the other identity columns.
    [Fact]
    public async Task IdentityTextAtTheLengthBoundRoundTripsThroughIntakeAndProcessing()
    {
        string connection = await DatabaseAsync(fixture);
        string widest = Widest(256);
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
        var message = Envelope(
            producer: widest,
            name: "exports.render",
            tenant: widest,
            correlation: widest,
            causation: widest
        );

        Assert.Equal(InboxReceiveResult.Queued, await ReceiveAsync(provider, message));
        Assert.Equal(768, await ScalarAsync<int>(connection, "octet_length(producer_key)"));
        Assert.Equal(InboxProcessingResult.Processed, await ProcessAsync(provider));
        var processed = Assert.Single(handled);
        Assert.Equal(widest, processed.ProducerKey);
        Assert.Equal(widest, processed.TenantKey);
        Assert.Equal(widest, processed.CorrelationId);
        Assert.Equal(widest, processed.CausationId);
    }

    // Distinct CJK ideographs, three UTF-8 bytes each, so the value does not compress away.
    private static string Widest(int length) => string.Create(length, 0, (characters, _) =>
        {
            for (int index = 0; index < characters.Length; index++)
                characters[index] = (char)(0x4E00 + (index * 7919 % 20000));
        });

    [Theory]
    [InlineData("00-0af7651916cd43dd8448eb211c80319c\0b7ad6b7169203331-01", "vendor=value")]
    [InlineData(Parent, "vendor=\0")]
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
            var row = await read.Set<InboxRow>().SingleAsync(Token);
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
            var row = await read.Set<InboxRow>().SingleAsync(Token);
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
            Assert.Empty(await read.Set<InboxRow>().ToArrayAsync(Token));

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

    private static async Task<T> ScalarAsync<T>(string connection, string expression)
    {
        await using var database = new NpgsqlConnection(connection);
        await database.OpenAsync(Token);
        await using var command = new NpgsqlCommand(
            $"SELECT {expression} FROM receiver.inbox",
            database
        );
        return (T)(await command.ExecuteScalarAsync(Token))!;
    }
}
