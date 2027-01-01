using System.Transactions;

namespace Gloaming.Messaging.StorageBehaviour;

// What the verification asks of the caller's connection and leaves behind on it: transactions that
// are open, its temporary table, a closed connection, a token cancelled before it or while it waits
// for a lock, and several connections at once.
public abstract class VerificationConnectionBehaviour : TableVerificationSuite
{
    [Fact]
    public async Task OpenTransaction_OnTheConnection_IsRejectedAndStaysUsable()
    {
        await using var harness = await HarnessAsync();
        var ddl = harness.Texts[0];
        var tables = harness.NewTables(ddl);
        var token = TestContext.Current.CancellationToken;
        await using (var transaction = await harness.Connection.BeginTransactionAsync(token))
        {
            await using var create = harness.Connection.CreateCommand();
            create.Transaction = transaction;
            create.CommandText = ddl.Create(tables);
            await create.ExecuteNonQueryAsync(token);

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                ddl.Verify(harness.Connection, tables, token)
            );
            await transaction.CommitAsync(token);
        }

        await ddl.Verify(harness.Connection, tables, token);
    }

    // The driver doesn't know a transaction that a migration script began. Its rows and the
    // transaction itself outlive the refusal.
    [Fact]
    public async Task TransactionBegunAsText_OnTheConnection_IsRejectedAndKeepsItsWork()
    {
        await using var harness = await HarnessAsync();
        var ddl = harness.Texts[0];
        var tables = harness.NewTables(ddl);
        await harness.ExecuteAsync("CREATE TABLE orders (id int NOT NULL)");
        await harness.ExecuteAsync(harness.BeginSql);
        await harness.ExecuteAsync(
            ddl.Create(tables) + "\nINSERT INTO orders VALUES (1), (2), (3);"
        );

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ddl.Verify(harness.Connection, tables, TestContext.Current.CancellationToken)
        );

        await harness.ExecuteAsync("COMMIT");
        Assert.Equal(3, await harness.CountAsync("SELECT count(*) FROM orders"));
        await ddl.Verify(harness.Connection, tables, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task AmbientTransaction_AroundTheVerification_IsRejected()
    {
        await using var harness = await HarnessAsync();
        var ddl = harness.Texts[0];
        var tables = harness.NewTables(ddl);
        await harness.ExecuteAsync(ddl.Create(tables));

        using (new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                ddl.Verify(harness.Connection, tables, TestContext.Current.CancellationToken)
            );
    }

    [Fact]
    public async Task TemporaryTable_AfterAPassedAndAFailedVerification_IsGone()
    {
        await using var harness = await HarnessAsync();
        var ddl = harness.Texts[0];
        var live = harness.NewTables(ddl);

        Assert.Empty(await harness.DifferencesAsync(ddl, live, ddl.Create(live)));
        Assert.Equal(0, await harness.CountAsync(harness.TemporaryTablesSql));
        Assert.NotEmpty(await harness.DifferencesAsync(ddl, harness.NewTables(ddl), "SELECT 1"));
        Assert.Equal(0, await harness.CountAsync(harness.TemporaryTablesSql));
    }

    // A migration that is still running on other tables: it holds uncommitted rows of every catalog
    // table that the verification reads, and on SQLite the one write lock.
    [Fact]
    public async Task UncommittedMigration_OfAnotherTable_DoesNotBlockTheVerification()
    {
        await using var harness = await HarnessAsync();
        var token = TestContext.Current.CancellationToken;
        await harness.BoundWaitsAsync();
        List<(VerifiedDdl Ddl, IReadOnlyList<StorageTable> Tables)> live = [];
        foreach (var ddl in harness.Texts)
        {
            live.Add((ddl, harness.NewTables(ddl)));
            await harness.ExecuteAsync(ddl.Create(live[^1].Tables));
        }

        await harness.ExecuteAsync("CREATE TABLE changed (id int NOT NULL, note int NULL)");
        await using var other = await harness.OpenAsync();
        await using var transaction = await other.BeginTransactionAsync(token);
        await using var migration = other.CreateCommand();
        migration.Transaction = transaction;
        migration.CommandText = """
            CREATE TABLE added (
                id int NOT NULL PRIMARY KEY CHECK (id > 0),
                note int NULL DEFAULT 1,
                parent int NULL REFERENCES added (id)
            );
            CREATE INDEX noted ON added (note) WHERE note IS NOT NULL;
            ALTER TABLE changed ADD region int NOT NULL DEFAULT 1 CHECK (region > 0);
            CREATE INDEX regions ON changed (region) WHERE note IS NOT NULL;
            """;
        await migration.ExecuteNonQueryAsync(token);

        foreach (var (ddl, tables) in live)
            await ddl.Verify(harness.Connection, tables, token);

        await transaction.CommitAsync(token);
    }

    [Fact]
    public async Task ClosedConnection_ForTheVerification_IsRejected()
    {
        await using var harness = await HarnessAsync();
        await using var connection = await harness.OpenAsync();
        await connection.CloseAsync();
        foreach (var ddl in harness.Texts)
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                ddl.Verify(
                    connection,
                    harness.NewTables(ddl),
                    TestContext.Current.CancellationToken
                )
            );
    }

    [Fact]
    public async Task TableVerification_WithACancelledToken_ThrowsTheCallersCancellation()
    {
        await using var harness = await HarnessAsync();
        var ddl = harness.Texts[0];
        using var caller = new CancellationTokenSource();
        await caller.CancelAsync();

        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ddl.Verify(harness.Connection, harness.NewTables(ddl), caller.Token)
        );

        Assert.Equal(caller.Token, cancelled.CancellationToken);
    }

    [Fact]
    public async Task TableVerification_CancelledWhileStatementWaits_ThrowsTheCallersCancellation()
    {
        await using var harness = await HarnessAsync();
        var ddl = harness.Texts[0];
        var tables = harness.NewTables(ddl);
        string sql = ddl.Create(tables);
        await harness.ExecuteAsync(sql);
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken
        );

        await using (await harness.HoldVerificationAsync(new DdlText(sql).QuotedTables().First()))
        {
            var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                harness.CancelOnceItWaitsAsync(
                    () => ddl.Verify(harness.Connection, tables, caller.Token),
                    caller
                )
            );

            Assert.Equal(caller.Token, cancelled.CancellationToken);
            var failure = cancelled.InnerException ?? cancelled;
            Assert.True(harness.IsWaitFailure(failure), $"{failure}");
        }

        Assert.Equal(0, await harness.CountAsync(harness.TemporaryTablesSql));
        await ddl.Verify(harness.Connection, tables, TestContext.Current.CancellationToken);
    }

    // Several replicas of an application that verify its tables when they start.
    [Fact]
    public async Task Verifications_OnSeveralConnectionsAtOnce_AllPass()
    {
        await using var harness = await HarnessAsync();
        var ddl = harness.Texts[0];
        var tables = harness.NewTables(ddl);
        await harness.ExecuteAsync(ddl.Create(tables));

        await Task.WhenAll(
            Enumerable
                .Range(0, 6)
                .Select(async _ =>
                {
                    await using var connection = await harness.OpenAsync();
                    for (int round = 0; round < 10; round++)
                        await ddl.Verify(connection, tables, TestContext.Current.CancellationToken);
                })
        );
    }
}
