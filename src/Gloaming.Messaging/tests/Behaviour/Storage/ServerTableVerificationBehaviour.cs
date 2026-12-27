namespace Gloaming.Messaging.StorageBehaviour;

// What the verification does on a server, which keeps checks and indexes that are not in force and
// shows from another session that a verification waits.
public abstract class ServerTableVerificationBehaviour
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    protected abstract Task<ServerTableVerificationHarness> HarnessAsync();

    // The catalog still lists it with the right definition, but rows that break it can exist, or
    // the statements can't use it.
    [Fact]
    public async Task CheckOrIndex_NotInForce_FailsVerificationByItsColumnUntilItIs()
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

    [Fact]
    public async Task TableVerification_CancelledWhileItsStatementWaits_ThrowsTheCallersCancellation()
    {
        await using var harness = await HarnessAsync();
        var ddl = harness.Texts[0];
        var tables = harness.NewTables(ddl);
        string sql = ddl.Create(tables);
        await harness.ExecuteAsync(sql);
        await using var holder = await harness.OpenAsync();
        await using var holding = await holder.BeginTransactionAsync(Token);
        await using (var hold = holder.CreateCommand())
        {
            hold.Transaction = holding;
            hold.CommandText = harness.HoldVerificationSql(new DdlText(sql).QuotedTables().First());
            await hold.ExecuteNonQueryAsync(Token);
        }

        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);

        var waiting = ddl.Verify(harness.Connection, tables, caller.Token);
        await harness.WaitForBlockedSessionAsync();
        await caller.CancelAsync();

        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        Assert.Equal(caller.Token, cancelled.CancellationToken);
    }
}
