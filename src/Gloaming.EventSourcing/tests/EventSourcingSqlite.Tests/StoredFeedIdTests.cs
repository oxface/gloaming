using Gloaming.EventSourcing.FeedBehaviour;
using Gloaming.EventSourcing.FeedProof;
using Gloaming.Tests.Infrastructure;
using static Gloaming.EventSourcing.FeedProof.FeedConsumer;

namespace Gloaming.EventSourcing.Sqlite.Tests;

// SQLite has no identifier type: the installed feed's identity is text, which other SQL can leave
// unreadable. PostgreSQL's uuid cannot be.
public sealed class StoredFeedIdTests(SqliteFixture sqlite)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly FeedLimits Limits = new(32, 1024 * 1024);

    private readonly SqliteFeedHarness _harness = new(sqlite);

    [Fact]
    public async Task StoredFeedId_ThatCannotBeRead_IsRejectedAsCorruptNamingItsColumn()
    {
        string connection = await _harness.CreateAsync();
        await _harness.LedgerAsync(connection, 1, 10);
        await using var services = _harness.Services(connection);
        var runner = _harness.Runner(services);
        var generation = Ledger();
        await runner.ProjectNextAsync(generation, LedgerProjection, Limits, Token);
        await _harness.SqlAsync(
            connection,
            $"UPDATE {_harness.FeedTable("feed_head")} SET feed_id = '{{' || feed_id || '}}'"
        );

        foreach (
            var call in new Func<Task>[]
            {
                () => _harness.ReadAsync(connection, _harness.Start, Limits),
                () => runner.ProjectNextAsync(generation, LedgerProjection, Limits, Token),
                () => runner.ActivateAsync(generation.Name, generation.Generation, null, Token),
            }
        )
        {
            var refused = await Assert.ThrowsAsync<InvalidDataException>(call);

            Assert.Contains("feed_id", refused.Message, StringComparison.Ordinal);
            Assert.Contains("feed_head", refused.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(
                _harness.Location.FeedId.ToString(),
                refused.Message,
                StringComparison.Ordinal
            );
        }
    }
}
