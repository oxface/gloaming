using System.Text.Json;
using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Messaging.SqlServer.IntegrationTests;

// The greatest number of routes that one claim can bind. The figure is the test's own, so it fails
// when the package counts another, and when the claim binds more parameters than the package counts.
public sealed class RouteLimitTests(SqlServerFixture sqlServer)
{
    private const int MaxRoutes = 2094;
    private const string Route = "billing.invoiced";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task RouteSelection_WithTheMostRoutes_ClaimsTheLastNamedRoute()
    {
        await using var harness = await SqlServerBilling.SqlClientAsync<RouteLimitTests>(
            sqlServer,
            readCommittedSnapshot: true,
            Token
        );
        var selected = Message(Route);
        await using (var transaction = await harness.BeginAsync())
        {
            foreach (var message in new[] { Message("billing.refunded"), selected })
                await harness.Outbox.EnqueueAsync(transaction.Transaction, message, Token);
            await transaction.CommitAsync();
        }

        var publisher = new RecordingPublisher();
        var dispatcher = harness.Dispatcher(publisher, options: Selecting(MaxRoutes));
        var session = await harness.OpenAsync();
        Assert.Equal(
            new OutboxDispatchResult(1, 0, 0),
            await dispatcher.DispatchAsync(session, 1, Token)
        );
        Assert.Equal(selected.MessageId, Assert.Single(publisher.Messages).MessageId);
    }

    // Neither call has a connection, so no statement was sent.
    [Fact]
    public void RouteSelection_OneRouteTooMany_IsRefusedBeforeAnyStatement()
    {
        var options = Selecting(MaxRoutes + 1);

        Assert.Throws<ArgumentException>("options", () =>
            new ServiceCollection().AddSqlServerOutboxDispatcher<
                RouteLimitTests,
                RecordingPublisher
            >(SqlServerBilling.Outbox, options)
        );
        Assert.Throws<ArgumentException>("options", () =>
            new SqlServerOutboxDispatcher<RouteLimitTests>(
                SqlServerBilling.Outbox,
                new RecordingPublisher(),
                options
            )
        );
    }

    // The last key is the route of the message to claim.
    private static OutboxDispatchOptions Selecting(int routes) =>
        new()
        {
            LeaseDuration = TimeSpan.FromSeconds(30),
            RetryDelay = TimeSpan.Zero,
            Routes = new OutboxRoutes.Only([
                .. Enumerable.Range(1, routes - 1).Select(index => $"billing.unused.{index}"),
                Route,
            ]),
        };

    private static OutgoingMessage Message(string route) =>
        new(Guid.NewGuid(), route, route, 1, JsonSerializer.SerializeToElement(7));
}
