using System.Text.Json;
using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using static Gloaming.Messaging.OutboxPostgres.IntegrationTests.OutboxProof;

namespace Gloaming.Messaging.OutboxPostgres.IntegrationTests;

[Collection("Messaging PostgreSQL")]
public sealed class StorabilityTests(PostgreSqlFixture postgres)
{
    private const string Parent = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01";

    [Theory]
    [InlineData("00-0af7651916cd43dd8448eb211c80319c\0b7ad6b7169203331-01", "vendor=value")]
    [InlineData(Parent, "vendor=\0")]
    public async Task UnusableTraceContextIsOmittedAndStagingCommits(string parent, string state)
    {
        string connection = await DatabaseAsync(postgres);
        string? retained = parent == Parent ? Parent : null;
        var message = await EnqueueAsync(connection, Message(parent, state));

        await using (var read = Context(connection))
        {
            var row = await read.Set<OutboxMessageRecord>().SingleAsync(Token);
            Assert.Equal(message.MessageId, row.MessageId);
            Assert.Equal(retained, row.TraceParent);
            Assert.Null(row.TraceState);
        }

        var publisher = new RecordingPublisher();
        await using var dispatcher = Context(connection);
        Assert.Equal(
            OutboxDispatchResult.Published,
            await Dispatcher(dispatcher, publisher).DispatchNextAsync(Token)
        );
        var delivered = Assert.Single(publisher.Messages);
        Assert.Equal(retained, delivered.TraceParent);
        Assert.Null(delivered.TraceState);
    }

    [Fact]
    public async Task ValidTraceContextRoundTripsThroughStagingAndDispatch()
    {
        string connection = await DatabaseAsync(postgres);
        const string state = "congo=t61rcWkgMzE,rojo=00f067aa0ba902b7";
        await EnqueueAsync(connection, Message(Parent, state));

        var publisher = new RecordingPublisher();
        await using var dispatcher = Context(connection);
        Assert.Equal(
            OutboxDispatchResult.Published,
            await Dispatcher(dispatcher, publisher).DispatchNextAsync(Token)
        );
        var delivered = Assert.Single(publisher.Messages);
        Assert.Equal(Parent, delivered.TraceParent);
        Assert.Equal(state, delivered.TraceState);
    }

    // Envelope text is bounded at construction, before Enqueue can stage it.
    [Theory]
    [InlineData("routeKey")]
    [InlineData("messageName")]
    [InlineData("tenantKey")]
    [InlineData("correlationId")]
    [InlineData("causationId")]
    public async Task IdentityTextLongerThan256CodeUnitsIsRejectedBeforeEnqueue(string field)
    {
        string connection = await DatabaseAsync(postgres);
        string bad = Widest(257);

        var rejection = Assert.Throws<ArgumentException>(() => Identity(field, bad));
        Assert.Equal(field, rejection.ParamName);

        var later = await EnqueueAsync(connection);
        await using var read = Context(connection);
        Assert.Equal(
            later.MessageId,
            (await read.Set<OutboxMessageRecord>().SingleAsync(Token)).MessageId
        );
    }

    // The widest admitted text: 256 code units of three-byte UTF-8, 768 bytes per field.
    [Fact]
    public async Task IdentityTextAtTheLengthBoundRoundTripsThroughStagingAndDispatch()
    {
        string connection = await DatabaseAsync(postgres);
        string widest = Widest(256);
        await EnqueueAsync(
            connection,
            new OutgoingMessage(
                Guid.NewGuid(),
                widest,
                widest,
                1,
                JsonSerializer.SerializeToElement(new { pages = 1 }),
                widest,
                widest,
                widest
            )
        );

        var publisher = new RecordingPublisher();
        await using var dispatcher = Context(connection);
        Assert.Equal(
            OutboxDispatchResult.Published,
            await Dispatcher(dispatcher, publisher).DispatchNextAsync(Token)
        );
        var delivered = Assert.Single(publisher.Messages);
        Assert.Equal(
            [widest, widest, widest, widest, widest],
            [
                delivered.RouteKey,
                delivered.MessageName,
                delivered.TenantKey,
                delivered.CorrelationId,
                delivered.CausationId,
            ]
        );
    }

    private static OutgoingMessage Identity(string field, string value) =>
        new(
            Guid.NewGuid(),
            field == "routeKey" ? value : "exports",
            field == "messageName" ? value : "exports.render",
            1,
            JsonSerializer.SerializeToElement(new { pages = 1 }),
            field == "tenantKey" ? value : "alpha",
            field == "correlationId" ? value : "conversation",
            field == "causationId" ? value : "parent"
        );

    // Distinct CJK ideographs, three UTF-8 bytes each, so the value does not compress away.
    private static string Widest(int length) => string.Create(length, 0, (characters, _) =>
        {
            for (int index = 0; index < characters.Length; index++)
                characters[index] = (char)(0x4E00 + (index * 7919 % 20000));
        });

    private static OutgoingMessage Message(string parent, string state) =>
        new(
            Guid.NewGuid(),
            "exports",
            "exports.render",
            1,
            JsonSerializer.SerializeToElement(new { pages = 1 }),
            traceParent: parent,
            traceState: state
        );
}
