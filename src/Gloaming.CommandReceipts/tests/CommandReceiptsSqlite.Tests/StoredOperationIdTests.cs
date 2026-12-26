using Microsoft.Data.Sqlite;

namespace Gloaming.CommandReceipts.Sqlite.Tests;

// SQLite has no identifier type: the column holds whatever text a writer gives it, and the store
// finds a receipt by the text it writes itself. PostgreSQL's uuid and SQL Server's uniqueidentifier
// compare values, so only SQLite's table needs to refuse another form.
public sealed class StoredOperationIdTests : IAsyncLifetime
{
    // SQLITE_CONSTRAINT_CHECK.
    private const int CheckFailed = 275;

    private readonly SqliteHarness _harness = new(deferred: true);
    private readonly SqliteConnection _session = new();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await _harness.CreateDatabaseAsync(Token);
        _session.ConnectionString = _harness.ConnectionString();
        await _session.OpenAsync(Token);
    }

    public async ValueTask DisposeAsync()
    {
        await _session.DisposeAsync();
        await _harness.DisposeAsync();
    }

    // Microsoft.Data.Sqlite writes a Guid parameter in upper case, so another writer needs no
    // mistake to store this row. The store did not find it: it raised no conflict for the other
    // input, let the command run again and stored a second receipt.
    [Fact]
    public async Task Receipt_InsertedWithAGuidParameter_IsRefusedByTheTableAndNeverStoredTwice()
    {
        var key = new CommandReceiptKey("tenant-a", "publish", Guid.NewGuid());
        var refusal = await Record.ExceptionAsync(() => InsertAsync(key.OperationId));

        await using (var transaction = _session.BeginTransaction())
        {
            Assert.Null(await SqliteHarness.Store.AcquireAsync(transaction, key, "other", Token));
            await SqliteHarness.Store.RetainAsync(transaction, key, "other", new(1, "two"), Token);
            await transaction.CommitAsync(Token);
        }

        await using var count = _session.CreateCommand();
        count.CommandText =
            $"SELECT count(*) FROM {_harness.ReceiptTable} WHERE lower(operation_id) = @id";
        count.Parameters.AddWithValue("id", key.OperationId.ToString());
        Assert.Equal(1L, await count.ExecuteScalarAsync(Token));
        Assert.Equal(CheckFailed, Assert.IsType<SqliteException>(refusal).SqliteExtendedErrorCode);
    }

    // The last insert differs from the refused ones only in the form, so nothing else refused them.
    [Fact]
    public async Task OperationId_InAnyFormButTheStoresOwn_IsRefusedByTheTable()
    {
        const string Own = "0af76519-16cd-43dd-8448-eb211c80319c";
        string[] others =
        [
            Own.ToUpperInvariant(),
            Own.Replace("-", "", StringComparison.Ordinal),
            $"{{{Own}}}",
            $"({Own})",
            $" {Own}",
            $"{Own}\n",
            // As long as an identifier, with its hyphens and one character wrong.
            Own.Replace('f', '-'),
            Own.Replace('f', 'g'),
        ];
        foreach (string other in others)
        {
            var refusal = await Assert.ThrowsAsync<SqliteException>(() => InsertAsync(other));
            Assert.Equal(CheckFailed, refusal.SqliteExtendedErrorCode);
        }

        await InsertAsync(Own);
    }

    private async Task InsertAsync(object operationId)
    {
        await using var insert = _session.CreateCommand();
        insert.CommandText = $"""
            INSERT INTO {_harness.ReceiptTable}
              (scope_key, operation, operation_id, format_version, input, result)
            VALUES ('tenant-a', 'publish', @id, 1, 'one', 'one')
            """;
        insert.Parameters.AddWithValue("id", operationId);
        await insert.ExecuteNonQueryAsync(Token);
    }
}
