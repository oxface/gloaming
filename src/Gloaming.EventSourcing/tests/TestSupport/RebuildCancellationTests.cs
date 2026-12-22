using System.Text.Json;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using static Gloaming.EventSourcing.TestSupport.RebuildConsumer;

namespace Gloaming.EventSourcing.TestSupport;

// Cancelling a rebuild whose replacement is executing on the server: its UPDATE waits on a row
// lock that another session holds. A single-writer database cannot run that competitor beside
// the rebuild's transaction (and Microsoft.Data.Sqlite runs async commands synchronously on the
// caller's thread), so only the server databases derive this class.
public abstract class RebuildCancellationTests(TestDatabase provider)
{
    [Fact]
    public async Task Rebuild_CancelledWhileWaitingOnTheServer_FailsAndCanBeRerunAfterRollback()
    {
        var (connection, id) = await SeedAsync(provider);
        await ExecuteAsync(provider, connection, SetStateSql(provider, """{"Amount":99}"""));
        await using (var database = Open(provider, connection))
        {
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            // Reads pass the competitor's row lock (MVCC on PostgreSQL, READ_COMMITTED_SNAPSHOT on
            // SQL Server), so the rebuild reaches its save and waits there. With the option off,
            // the rebuild's read waits on the lock instead; the cancellation then lands there.
            await using var holder = provider.Connect(connection);
            await holder.OpenAsync(Token);
            await using var holding = await holder.BeginTransactionAsync(Token);
            await using (var hold = holder.CreateCommand())
            {
                hold.Transaction = holding;
                hold.CommandText = SetStateVersionSql(provider, 2);
                await hold.ExecuteNonQueryAsync(Token);
            }

            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
            var saving = new LedgerRebuilder(database).RebuildAsync(id, cancellation.Token);
            await provider.WaitForBlockedSessionAsync(connection, Token);
            Assert.False(saving.IsCompleted);
            await cancellation.CancelAsync();
            // The provider chooses the exception for a command cancelled on the server: SqlClient
            // can report a DbUpdateException over "Operation cancelled by user" instead of an
            // OperationCanceledException, depending on when its attention lands. The guarantee
            // under test is the rollback below, so only the failure is asserted.
            Assert.NotNull(await Record.ExceptionAsync(() => saving));
            await holding.RollbackAsync(Token);
            await transaction.RollbackAsync(Token);
        }

        await using (var read = Open(provider, connection))
        {
            Assert.Equal(
                99,
                (await read.Set<BalanceRow>().SingleAsync(Token))
                    .State.Deserialize<Balance>()!
                    .Amount
            );
        }

        await using (var fresh = Open(provider, connection))
        {
            await using var transaction = await fresh.Database.BeginTransactionAsync(Token);
            await new LedgerRebuilder(fresh).RebuildAsync(id, Token);
            await transaction.CommitAsync(Token);
        }

        await AssertCommittedAsync(provider, connection, id);
    }
}
