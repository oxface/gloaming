using Microsoft.Data.Sqlite;

namespace Gloaming.CommandReceipts.Sqlite.Tests;

// What only the SQLite store does: its identifier rule, and failing closed when a deferred
// caller transaction read before acquiring and another writer committed since.
public sealed class SqliteReceiptTests : IAsyncLifetime
{
    private readonly SqliteHarness harness = new(deferred: true);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => await harness.CreateDatabaseAsync(Token);

    public ValueTask DisposeAsync() => harness.DisposeAsync();

    [Fact]
    public async Task ADeferredTransactionThatReadBeforeAnotherCommitFailsClosed()
    {
        var key = new CommandReceiptKey("tenant-a", "publish", Guid.NewGuid());
        await using var stale = new SqliteConnection(harness.ConnectionString(timeoutSeconds: 1));
        await stale.OpenAsync(Token);
        await using var transaction = stale.BeginTransaction(deferred: true);
        await using (var read = stale.CreateCommand())
        {
            read.Transaction = transaction;
            read.CommandText = $"SELECT count(*) FROM {harness.ReceiptTable}";
            Assert.Equal(0L, await read.ExecuteScalarAsync(Token));
        }

        await using (var winner = await harness.OpenAsync(Token))
        {
            await using var committed = await harness.BeginAsync(winner, Token);
            Assert.Null(await SqliteHarness.Store.AcquireAsync(committed, key, "input", Token));
            await SqliteHarness.Store.RetainAsync(committed, key, "input", new(1, "won"), Token);
            await committed.CommitAsync(Token);
        }

        var error = await Assert.ThrowsAsync<SqliteException>(() =>
            SqliteHarness.Store.AcquireAsync(transaction, key, "input", Token)
        );
        Assert.Equal(5, error.SqliteErrorCode);
        Assert.Equal(517, error.SqliteExtendedErrorCode);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("receipts\0shadow")]
    public void StoreRejectsInvalidNamesWithTheRuleForThatParameter(string name)
    {
        AssertRule("schema", () => new SqliteCommandReceipts(name));
        AssertRule("table", () => new SqliteCommandReceipts("main", name));
    }

    private static void AssertRule(string parameter, Func<object> configure)
    {
        var error = Assert.Throws<ArgumentException>(configure);
        Assert.Equal(parameter, error.ParamName);
        Assert.Equal(
            new ArgumentException(
                "Use a nonblank SQLite identifier with no NUL character.",
                parameter
            ).Message,
            error.Message
        );
    }
}
