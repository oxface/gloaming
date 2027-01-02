using System.Data.Common;
using Gloaming.Agents.Behaviour;
using Gloaming.Samples.AgentPersistenceDemo;
using Gloaming.Tests.Infrastructure;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Gloaming.Agents.Sqlite.Tests;

// EF begins IMMEDIATE transactions, which wait for another writer before the removal is called. Only in
// a deferred one that the application begins itself does the removal wait, and only there can a write
// have an older view.
public sealed class SqliteHeldRemovalTests(SqliteFixture sqlite)
    : CheckpointRemovalProof(new SqliteDatabase(sqlite))
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Removal_BesideAnotherWriter_EndsAtTheCommandTimeoutAndDeletesNothing(
        bool cancelled
    )
    {
        var connection = await DatabaseAsync();
        await WriteAndCommitAsync(connection, "first", 1);
        await WriteAndCommitAsync(connection, "second", 2);
        await using (var writer = Open(connection))
        {
            await using var writing = await writer.Database.BeginTransactionAsync(Token);
            await using var database = Open(Provider.WithWriterWait(connection, 1));
            await using var transaction = await BeginDeferredAsync(database);
            using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);

            var failed = await Assert.ThrowsAnyAsync<Exception>(() =>
                cancelled
                    ? SqliteLockWait.CancelOnceItWaitsAsync(
                        (SqliteConnection)database.Database.GetDbConnection(),
                        () => RemoveAsync(database, before: 50, cancellationToken: caller.Token),
                        caller
                    )
                    : RemoveAsync(database, before: 50)
            );

            if (cancelled)
                Assert.Equal(
                    caller.Token,
                    Assert
                        .IsType<OperationCanceledException>(failed, exactMatch: false)
                        .CancellationToken
                );
            Assert.True(
                Provider.IsWriterExcluded(
                    Assert.IsType<DbException>(failed.GetBaseException(), exactMatch: false)
                )
            );
            await transaction.RollbackAsync(Token);
        }

        Assert.Equal(["first", "second"], await RemainingAsync(connection));
        Assert.Equal(1, await RemoveAndCommitAsync(connection, before: 50));
    }

    [Fact]
    public async Task Write_FromAViewOlderThanARemovedCheckpoint_IsRefused()
    {
        var connection = await DatabaseAsync();

        var refused = await WriteFromAnOlderViewAsync(connection, BeginDeferredAsync);

        Assert.NotNull(refused);
        // SQLITE_BUSY_SNAPSHOT
        Assert.Equal(
            517,
            Assert.IsType<SqliteException>(refused.GetBaseException()).SqliteExtendedErrorCode
        );
        Assert.Equal(["third"], await RemainingAsync(connection));
    }

    private static async Task<IDbContextTransaction> BeginDeferredAsync(DemoContext database)
    {
        await database.Database.OpenConnectionAsync(Token);
        var connection = (SqliteConnection)database.Database.GetDbConnection();
        return (
            await database.Database.UseTransactionAsync(
                connection.BeginTransaction(deferred: true),
                Token
            )
        )!;
    }
}
