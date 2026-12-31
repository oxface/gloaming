using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.Messaging.SqlServer.IntegrationTests;

// Every operation's result where a session setting or a trigger of the consumer's changes what
// SqlClient reports, and at the compatibility levels that SQL Server 2022 has.
public sealed class DueIntentResultTests(SqlServerFixture sqlServer) : DueIntentSuite<BillingStore>
{
    // SET NOCOUNT ON, left on a pooled session, makes ExecuteNonQuery report -1 rows.
    [Fact]
    public async Task DueIntentResults_OnASessionWithNoCountOn_AreUnchanged()
    {
        await using var harness = await SqlServerScheduling.CreateAsync<BillingStore>(sqlServer);

        await AssertResultsAsync(harness, "SET NOCOUNT ON");
    }

    [Theory]
    [InlineData(100)]
    [InlineData(120)]
    [InlineData(130)]
    [InlineData(160)]
    public async Task DueIntentResults_AtEachCompatibilityLevel_AreUnchanged(int level)
    {
        await using var harness = await SqlServerScheduling.CreateAsync<BillingStore>(sqlServer);
        await harness.ExecuteAsync($"ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = {level}");

        await AssertResultsAsync(harness, "SET NOCOUNT OFF");
    }

    // Each trigger changes two rows of its own, which add to ExecuteNonQuery's count, and returns a
    // result set that looks like the release's before the release's own arrives.
    [Fact]
    public async Task DueIntentResults_BesideTriggersThatChangeAndReturnRows_AreUnchanged()
    {
        await using var harness = await SqlServerScheduling.CreateAsync<BillingStore>(sqlServer);
        await harness.ExecuteAsync("CREATE TABLE billing.audit (step int)");
        foreach (
            var (name, table) in new[]
            {
                ("intents", harness.DueIntentTable),
                ("outbox", harness.Storage.OutboxTable),
            }
        )
            await harness.ExecuteAsync(
                $"""
                CREATE TRIGGER billing.audit_{name} ON {table} AFTER INSERT, UPDATE, DELETE AS
                BEGIN
                    INSERT INTO billing.audit (step) VALUES (1), (2);
                    SELECT NEWID() AS gloaming_message_id;
                END
                """
            );

        await AssertResultsAsync(harness, "SET NOCOUNT OFF");
        Assert.NotEqual(0, await harness.CountAsync("billing.audit"));
    }

    // Every operation's result, on sessions with the given setting.
    private static async Task AssertResultsAsync(
        SqlServerScheduling.Harness<BillingStore> harness,
        string setting
    )
    {
        var intents = harness.DueIntents();
        var schedule = Guid.NewGuid();
        var key = Occurrence();
        var released = Message();
        await using var transaction = await harness.Storage.BeginAsync();
        await harness.ExecuteAsync(setting, transaction);
        var open = transaction.Transaction;
        await intents.StageAsync(open, key, Due, Message(), Token);
        await intents.StageAsync(open, Occurrence(), Due, released, Token);
        for (int index = 0; index < 3; index++)
            await intents.StageAsync(open, Occurrence(schedule: schedule), Due, Message(), Token);

        Assert.Equal(
            DueIntentSuppression.Suppressed,
            await intents.SuppressAsync(open, key, Token)
        );
        Assert.Equal(
            new(2, true),
            await intents.SuppressPendingAsync(open, Scope, schedule, 2, Token)
        );
        Assert.Equal(
            new(1, false),
            await intents.SuppressPendingAsync(open, Scope, schedule, 2, Token)
        );
        Assert.Equal([released.MessageId], await intents.ReleaseAsync(open, Scope, Due, 10, Token));
        Assert.Empty(await intents.ReleaseAsync(open, Scope, Due, 10, Token));
        Assert.Equal(5, await harness.DeleteClosedAsync(open, Scope, Due.AddYears(100), 10));
        await transaction.CommitAsync();
    }
}
