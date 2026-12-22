using Gloaming.EventSourcing.FeedBehaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static Gloaming.EventSourcing.FeedProof.FeedConsumer;

namespace Gloaming.EventSourcing.Postgres.IntegrationTests;

// The only feed proof that needs a process boundary: death inside the library-owned turn,
// before its commit. The in-process feed proofs, including a lost commit response, live in
// EventSourcingPostgres.Tests.
public sealed class FeedProcessDeathTests(PostgreSqlFixture postgres)
    : IClassFixture<PostgreSqlFixture>
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("staged")]
    [InlineData("saved")]
    public async Task Turn_WhenItsProcessDiesBeforeCommit_LeavesNoOutputAndItsEventsForTheNextTurn(
        string phase
    )
    {
        var harness = new PostgresFeedHarness(postgres);
        string connection = await harness.CreateAsync();
        await harness.LedgerAsync(connection, 1, 10);
        await using var child = new ChildHost(
            typeof(FeedProof.Application).Assembly,
            new Dictionary<string, string> { ["FEED_CONNECTION"] = connection },
            phase
        );
        await child.WaitForOutputAsync(phase.ToUpperInvariant(), Token);
        await child.KillAsync(Token);
        await using var services = harness.Services(connection);
        var result = await harness
            .Runner(services)
            .ProjectNextAsync(Ledger(), LedgerProjection, new(32, 1024 * 1024), Token);
        Assert.Equal(ProjectionTurnStatus.Applied, result.Status);
        await using var scope = services.CreateAsyncScope();
        Assert.Equal(
            10,
            (
                await scope
                    .ServiceProvider.GetRequiredService<Views>()
                    .Set<LedgerView>()
                    .SingleAsync(Token)
            ).Amount
        );
    }
}
