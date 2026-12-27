using Gloaming.Agents.Behaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Agents.Sqlite.Tests;

public sealed class SqliteStoreCancellationTests(SqliteFixture sqlite)
    : StoreCancellationBehaviour(new SqliteDatabase(sqlite))
{
    // Microsoft.Data.Sqlite doesn't end a wait for the write lock, so the caller receives the cancellation
    // when the command timeout ends it.
    [Fact]
    public async Task HistoryStore_CancelledWhileItWaitsForTheWriteLock_ThrowsTheCallersCancellationAfterTheTimeout()
    {
        var connection = await DatabaseAsync();
        await using var writer = Open(connection);
        await using var writing = await writer.Database.BeginTransactionAsync(Token);
        await using var database = Open(Provider.WithWriterWait(connection, 1));
        await database.Database.OpenConnectionAsync(Token);
        var store = await OperationAsync(database, "history store");
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);

        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            SqliteLockWait.CancelOnceItWaitsAsync(
                (SqliteConnection)database.Database.GetDbConnection(),
                () => store(caller.Token),
                caller
            )
        );

        Assert.Equal(caller.Token, cancelled.CancellationToken);
        var update = Assert.IsType<DbUpdateException>(cancelled.InnerException);
        Assert.True(
            Provider.IsWriterExcluded(Assert.IsType<SqliteException>(update.InnerException))
        );
    }
}
