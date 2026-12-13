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
