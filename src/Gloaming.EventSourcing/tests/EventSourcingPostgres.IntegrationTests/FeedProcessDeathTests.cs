using Gloaming.EventSourcing.EntityFrameworkCore.Postgres;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static Gloaming.EventSourcing.FeedProof.FeedConsumer;

namespace Gloaming.EventSourcing.Postgres.IntegrationTests;

// The only feed proof that needs a process boundary; the in-process feed proofs live in
// EventSourcingPostgres.Tests.
public sealed class FeedProcessDeathTests(PostgreSqlFixture postgres)
    : IClassFixture<PostgreSqlFixture>
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("staged", false)]
    [InlineData("saved", false)]
    [InlineData("committed", true)]
    public async Task ProcessDeathRecoversProjectionRowsAndRetainedProgressTogether(
        string phase,
        bool committed
    )
    {
        string connection = await postgres.CreateDatabaseAsync(Token);
        await SchemaAsync(connection, Token);
        await InstallAsync(connection, Token);
        await LedgerAsync(connection, 1, 10, Token);
        await using var child = new ChildHost(
            typeof(FeedProof.Application).Assembly,
            new Dictionary<string, string> { ["FEED_CONNECTION"] = connection },
            phase
        );
        await child.WaitForOutputAsync(phase.ToUpperInvariant(), Token);
        await child.KillAsync(Token);
        await using var services = Services(connection);
        var result = await Feed(services).ProjectNextAsync(Ledger(), new(32, 1024 * 1024), Token);
        Assert.Equal(committed ? ProjectionStatus.NoWork : ProjectionStatus.Applied, result.Status);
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
