using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Messaging.Postgres;
using Gloaming.Messaging.TestSupport;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static Gloaming.Messaging.OutboxPostgres.IntegrationTests.OutboxProof;

namespace Gloaming.Messaging.OutboxPostgres.IntegrationTests;

public sealed class RouteSelectionTests(PostgreSqlFixture postgres)
{
    [Fact]
    public async Task RouteSelection_MutatedAfterConstruction_ChangesOnlyANewDispatcher()
    {
        var connection = await DatabaseAsync(postgres);
        await EnqueueAsync(connection, ForRoute("original"));
        await EnqueueAsync(connection, ForRoute("replacement"));
        var routes = new List<string> { "original" };
        var publisher = new RecordingPublisher();
        await using var database = Context(connection);
        var dispatcher = Select(database, publisher, routes);
        routes.Clear();
        routes.Add("replacement");
        Assert.Equal(OutboxDispatchResult.Published, await dispatcher.DispatchNextAsync(Token));
        Assert.Equal("original", Assert.Single(publisher.Messages).RouteKey);
        Assert.Equal(OutboxDispatchResult.NoWork, await dispatcher.DispatchNextAsync(Token));
        Assert.Equal(
            OutboxDispatchResult.Published,
            await Select(database, publisher, routes).DispatchNextAsync(Token)
        );
        Assert.Equal(
            (IEnumerable<string>)["original", "replacement"],
            publisher.Messages.Select(message => message.RouteKey)
        );
    }

    [Theory]
    [InlineData("empty")]
    [InlineData("blank")]
    [InlineData("null-entry")]
    public void RouteSelection_EmptyBlankOrNull_IsRejectedOnConstructionAndRegistration(string kind)
    {
        IReadOnlyCollection<string> routes = kind switch
        {
            "empty" => [],
            "blank" => ["accepted", "  "],
            _ => [null!],
        };
        using var database = Context("Host=not-opened;Database=unused;Username=unused");
        Assert.Throws<ArgumentException>(() => Select(database, new RecordingPublisher(), routes));
        Assert.Throws<ArgumentException>(() =>
            new ServiceCollection().AddPostgresOutboxDispatcher<OutboxConsumer, RecordingPublisher>(
                Table,
                new()
                {
                    LeaseDuration = TimeSpan.FromSeconds(30),
                    RetryDelay = TimeSpan.Zero,
                    RouteKeys = routes,
                }
            )
        );
    }

    private static OutgoingMessage ForRoute(string route) =>
        new(Guid.NewGuid(), route, "exports.render", 2, Message().Payload);

    private static ContextDispatcher<OutboxConsumer> Select(
        OutboxConsumer database,
        RecordingPublisher publisher,
        IReadOnlyCollection<string> routes
    ) =>
        RegisteredDispatcher.Create(
            database,
            publisher,
            new()
            {
                LeaseDuration = TimeSpan.FromSeconds(30),
                RetryDelay = TimeSpan.Zero,
                RouteKeys = routes,
            }
        );
}
