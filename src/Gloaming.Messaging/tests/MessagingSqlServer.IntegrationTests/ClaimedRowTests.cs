using System.Text.Json;
using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.Messaging.SqlServer.IntegrationTests;

// The claimed rows leave their command as a result set, whose columns are read by position. The shared
// payload cases (Payload_AtTheBudget…) prove a payload of a megabyte.
public sealed class ClaimedRowTests(SqlServerFixture sqlServer) : SqlServerProof(sqlServer)
{
    private readonly RecordingPublisher _publisher = new();

    [Fact]
    public async Task ClaimedText_AtTheEnvelopesLimits_IsPublishedWhole()
    {
        var message = new OutgoingMessage(
            Guid.NewGuid(),
            Longest('r'),
            Longest('n'),
            1,
            JsonSerializer.SerializeToElement(7),
            Longest('t'),
            Longest('c'),
            Longest('a'),
            "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01",
            "vendor=" + new string('s', 505)
        );

        var published = await PublishAsync(message);

        Assert.Equal(message.MessageId, published.MessageId);
        Assert.Equal(message.RouteKey, published.RouteKey);
        Assert.Equal(message.MessageName, published.MessageName);
        Assert.Equal(message.TenantKey, published.TenantKey);
        Assert.Equal(message.CorrelationId, published.CorrelationId);
        Assert.Equal(message.CausationId, published.CausationId);
        Assert.Equal(message.TraceParent, published.TraceParent);
        Assert.Equal(message.TraceState, published.TraceState);
    }

    [Fact]
    public async Task ClaimedOptionalValues_NotStored_ArePublishedAsNull()
    {
        var published = await PublishAsync(Message());

        Assert.Null(published.TenantKey);
        Assert.Null(published.CorrelationId);
        Assert.Null(published.CausationId);
        Assert.Null(published.TraceParent);
        Assert.Null(published.TraceState);
    }

    // The policy receives each count with this failure added.
    [Fact]
    public async Task ClaimedNumbers_AtOrBeyondTheInt32Limit_ArriveExactly()
    {
        var message = new OutgoingMessage(
            Guid.NewGuid(),
            Route,
            Route,
            int.MaxValue,
            JsonSerializer.SerializeToElement(7)
        );
        await EnqueueAsync(message);
        OutboxFailure? failure = null;
        var policy = new OutboxPolicy<Billing>(seen =>
        {
            failure = seen;
            return new FailureDecision.DeadLetter("billing.refused");
        });
        _publisher.Failing = true;
        var dispatcher = Harness.Dispatcher(_publisher, policy);
        var session = await Harness.OpenAsync();

        await Harness.SetAsync(
            Harness.OutboxTable,
            message.MessageId,
            """
            attempts = 9000000000000000001, failure_count = 9000000000000000001,
            failures_since_redrive = 5000000001, last_failed_at = SYSDATETIMEOFFSET(),
            last_failure_code = N'refused', dead_lettered_at = NULL
            """
        );

        Assert.Equal(
            new OutboxDispatchResult(0, 1, 0),
            await dispatcher.DispatchAsync(session, 1, Token)
        );
        Assert.NotNull(failure);
        Assert.Equal(int.MaxValue, failure.Message.SchemaVersion);
        Assert.Equal(9_000_000_000_000_000_002, failure.FailureCount);
        Assert.Equal(5_000_000_002, failure.FailuresSinceRedrive);
    }

    // 256 characters, the last of them another one.
    private static string Longest(char character) => new string(character, 255) + "é";

    private async Task<OutgoingMessage> PublishAsync(OutgoingMessage message)
    {
        await EnqueueAsync(message);
        Assert.Equal(
            new OutboxDispatchResult(1, 0, 0),
            await Harness.Dispatcher(_publisher).DispatchAsync(await Harness.OpenAsync(), 1, Token)
        );
        return Assert.Single(_publisher.Messages);
    }
}
