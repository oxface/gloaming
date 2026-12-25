using System.Text;
using System.Text.Json;
using Gloaming.EventSourcing.FeedProof;
using static Gloaming.EventSourcing.FeedProof.FeedConsumer;

namespace Gloaming.EventSourcing.FeedBehaviour;

// A retained checkpoint that other SQL left unreadable. Each database derives this class once.
public abstract class FeedCheckpointBehaviour(FeedHarness harness)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly FeedLimits Limits = new(32, 1024 * 1024);

    // A cursor is base64 of a JSON object: each case breaks another layer of that.
    public static TheoryData<string, bool> UnreadableCursors =>
        new()
        {
            { "stored fragment", false },
            { " ", false },
            { Base64("null"), false },
            { Base64("""{"stored fragment":"""), true },
        };

    [Theory]
    [MemberData(nameof(UnreadableCursors))]
    public async Task StoredCursor_ThatCannotBeRead_IsRejectedAsCorruptNamingTheGeneration(
        string cursor,
        bool brokenJson
    )
    {
        string connection = await harness.CreateAsync();
        await harness.LedgerAsync(connection, 1, 10);
        await using var services = harness.Services(connection);
        var runner = harness.Runner(services);
        var generation = Ledger();
        await runner.ProjectNextAsync(generation, LedgerProjection, Limits, Token);
        await harness.SqlAsync(
            connection,
            $"UPDATE {harness.FeedTable("projection_checkpoints")} SET cursor = '{cursor}'"
        );

        foreach (
            var call in new Func<Task>[]
            {
                () => runner.ProjectNextAsync(generation, LedgerProjection, Limits, Token),
                () => runner.ActivateAsync(generation.Name, generation.Generation, null, Token),
            }
        )
        {
            var refused = await Assert.ThrowsAsync<InvalidDataException>(call);
            Assert.NotNull(refused.InnerException);
            if (brokenJson)
                Assert.IsAssignableFrom<JsonException>(refused.InnerException.InnerException);

            Assert.Contains(generation.Name, refused.Message, StringComparison.Ordinal);
            Assert.Contains(generation.Generation, refused.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("fragment", refused.Message, StringComparison.Ordinal);
        }

        Assert.Equal(
            (null, generation.DefinitionId, cursor),
            await harness.ObserveAsync(connection, generation.Name, generation.Generation, Token)
        );
    }

    private static string Base64(string text) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(text));
}
