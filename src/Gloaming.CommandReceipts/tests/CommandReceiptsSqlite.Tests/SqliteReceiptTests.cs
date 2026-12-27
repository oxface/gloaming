using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Gloaming.CommandReceipts.Sqlite.Tests;

// What only the SQLite store does: its identifier rule, a deterministic deferred contention
// case, failing closed when a deferred caller transaction read before acquiring and another
// writer committed since, and refusing a stored version that only a SQLite column can hold.
public sealed class SqliteReceiptTests : IAsyncLifetime
{
    private readonly SqliteHarness _harness = new(deferred: true);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => await _harness.CreateDatabaseAsync(Token);

    public ValueTask DisposeAsync() => _harness.DisposeAsync();

    // SQLite's INTEGER is 64-bit, so the table's check admits a version that the store can't read.
    [Fact]
    public async Task StoredFormatVersion_LargerThanInt32_ThrowsInvalidData()
    {
        var key = new CommandReceiptKey("tenant-a", "publish", Guid.NewGuid());
        await using var connection = await _harness.OpenAsync(Token);
        await using (var written = await _harness.BeginAsync(connection, Token))
        {
            await SqliteHarness.Store.RetainAsync(written, key, "input", new(1, "result"), Token);
            await written.CommitAsync(Token);
        }

        await using (var damage = connection.CreateCommand())
        {
            damage.CommandText = $"UPDATE {_harness.ReceiptTable} SET format_version = 2147483648";
            await damage.ExecuteNonQueryAsync(Token);
        }

        await using var reading = await _harness.BeginAsync(connection, Token);
        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            SqliteHarness.Store.AcquireAsync(reading, key, "input", Token)
        );
        Assert.IsType<OverflowException>(error.InnerException);
    }

    [Fact]
    public async Task DeferredTransaction_ThatReadBeforeAnotherCommit_FailsClosedOnAcquire()
    {
        var key = new CommandReceiptKey("tenant-a", "publish", Guid.NewGuid());
        await using var stale = new SqliteConnection(_harness.ConnectionString(timeoutSeconds: 1));
        await stale.OpenAsync(Token);
        await using var transaction = stale.BeginTransaction(deferred: true);
        await using (var read = stale.CreateCommand())
        {
            read.Transaction = transaction;
            read.CommandText = $"SELECT count(*) FROM {_harness.ReceiptTable}";
            Assert.Equal(0L, await read.ExecuteScalarAsync(Token));
        }

        await using (var winner = await _harness.OpenAsync(Token))
        {
            await using var committed = await _harness.BeginAsync(winner, Token);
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

    // Deterministic contention: the holder has acquired but written nothing yet, so only the
    // store's own write lock can stop a deferred competitor from reading past it.
    [Fact]
    public async Task DeferredCompetitor_WhileTheHolderHasNotWritten_FailsBusyOnAcquire()
    {
        var key = new CommandReceiptKey("tenant-a", "publish", Guid.NewGuid());
        await using var holder = await _harness.OpenAsync(Token);
        await using var held = await _harness.BeginAsync(holder, Token);
        Assert.Null(await SqliteHarness.Store.AcquireAsync(held, key, "input", Token));

        await using (
            var competitor = new SqliteConnection(_harness.ConnectionString(timeoutSeconds: 1))
        )
        {
            await competitor.OpenAsync(Token);
            await using var competing = competitor.BeginTransaction(deferred: true);
            var error = await Assert.ThrowsAsync<SqliteException>(() =>
                SqliteHarness.Store.AcquireAsync(competing, key, "input", Token)
            );
            Assert.Equal(5, error.SqliteErrorCode);
        }

        await SqliteHarness.Store.RetainAsync(held, key, "input", new(1, "held"), Token);
        await held.CommitAsync(Token);

        await using var fresh = await _harness.OpenAsync(Token);
        await using var replay = await _harness.BeginAsync(fresh, Token);
        Assert.Equal(
            new CommandReceiptContent(1, "held"),
            await SqliteHarness.Store.AcquireAsync(replay, key, "input", Token)
        );
    }

    // EF begins the transaction on the connection it was given, and the store's commands run on
    // that connection under its default timeout.
    [Theory]
    [InlineData(5, 5)]
    [InlineData(null, 77)]
    public async Task ReceiptCommand_OnAConnectionEfUses_HasEfsConfiguredTimeoutOrElseTheConnectionStrings(
        int? configured,
        int expected
    )
    {
        var key = new CommandReceiptKey("tenant-a", "publish", Guid.NewGuid());
        await using var session = new RecordingConnection(
            _harness.ConnectionString(timeoutSeconds: 77)
        );
        await using var context = new DbContext(
            new DbContextOptionsBuilder()
                .UseSqlite(session, ef => ef.CommandTimeout(configured))
                .Options
        );
        await using var transaction = await context.Database.BeginTransactionAsync(Token);

        var native = transaction.GetDbTransaction();
        Assert.Null(await SqliteHarness.Store.AcquireAsync(native, key, "input", Token));
        await SqliteHarness.Store.RetainAsync(native, key, "input", new(1, "won"), Token);

        // The lock, the read and the insert.
        var commands = session.Commands.Where(x => x.CommandText.Contains("\"main\"."));
        Assert.Equal(Enumerable.Repeat(expected, 3), commands.Select(x => x.CommandTimeout));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("receipts\0shadow")]
    public void Identifier_BlankOrWithNul_IsRejected(string name)
    {
        Assert.Throws<ArgumentException>("schema", () => new SqliteCommandReceipts(name));
        Assert.Throws<ArgumentException>("table", () => new SqliteCommandReceipts("main", name));
    }

    // Keeps every command the connection creates.
    private sealed class RecordingConnection(string connectionString)
        : SqliteConnection(connectionString)
    {
        internal List<SqliteCommand> Commands { get; } = [];

        public override SqliteCommand CreateCommand()
        {
            var command = base.CreateCommand();
            Commands.Add(command);
            return command;
        }
    }
}
