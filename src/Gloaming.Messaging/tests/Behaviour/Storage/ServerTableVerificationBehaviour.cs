namespace Gloaming.Messaging.StorageBehaviour;

// What the verification does on a server, which keeps constraints and indexes that are not in force.
public abstract class ServerTableVerificationBehaviour
{
    protected abstract Task<ServerTableVerificationHarness> HarnessAsync();

    // The catalog still lists it with the right definition, but rows that break it can exist, or
    // the statements can't use it.
    [Fact]
    public async Task ConstraintOrIndex_NotInForce_FailsVerificationByItsColumnUntilItIs()
    {
        await using var harness = await HarnessAsync();
        var outbox = harness.Texts.Single(text => text.Role == "outbox");
        int count = harness.OutOfForce(outbox.Create(harness.NewTables(outbox))).Count;
        Assert.NotEqual(0, count);
        for (int index = 0; index < count; index++)
        {
            var tables = harness.NewTables(outbox);
            string sql = outbox.Create(tables);
            var (disable, names, enable) = harness.OutOfForce(sql)[index];

            string difference = Assert.Single(
                await harness.DifferencesAsync(outbox, tables, sql + "\n" + disable)
            );

            Assert.All(names, name => Assert.Contains(name, difference, StringComparison.Ordinal));
            Assert.Empty(await harness.DifferencesAsync(outbox, tables, enable));
        }
    }
}
