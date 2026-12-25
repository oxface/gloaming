using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using static Gloaming.EventSourcing.EventStoreBehaviour.RebuildConsumer;

namespace Gloaming.EventSourcing.EventStoreBehaviour;

// Repairs that race another writer where reads see the last committed version of a row another
// transaction is changing: PostgreSQL, and SQL Server with READ_COMMITTED_SNAPSHOT on. The repair
// then captures a head that is about to be superseded and loses at its save. Where reads wait for
// writers it cannot lose this way; see SqlServerLockingRepairTests.
public abstract class VersionedReadRepairBehaviour(TestDatabase provider)
{
    [Fact]
    public async Task Rebuild_OvertakenByAnAppend_FailsAndAFreshRebuildUsesTheNewHead()
    {
        var (connection, id) = await SeedAsync(provider);
        await ExecuteAsync(provider, connection, SetStateSql(provider, """{"Amount":99}"""));
        await using var repair = Open(provider, connection);
        await using var repairTransaction = await repair.Database.BeginTransactionAsync(Token);
        await using (var writer = Open(provider, connection))
        {
            await using var transaction = await writer.Database.BeginTransactionAsync(Token);
            var store = new LedgerStore(writer);
            var aggregate = (await store.GetForWritingAsync(id, cancellationToken: Token))!;
            aggregate.Move(1);
            await store.AppendAsync(aggregate, Token);
            await writer.SaveChangesAsync(Token);
            // The uncommitted append holds the header row: the repair reads the old head and
            // its save waits on that lock until the append commits.
            var repairing = new LedgerRebuilder(repair).RebuildAsync(id, Token);
            await provider.WaitForBlockedSessionAsync(connection, Token);
            await transaction.CommitAsync(Token);
            await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => repairing);
        }

        await repairTransaction.RollbackAsync(Token);
        await AssertCommittedAsync(provider, connection, id, 100, 3);
        await using var fresh = Open(provider, connection);
        await using var freshTransaction = await fresh.Database.BeginTransactionAsync(Token);
        Assert.Equal(3, (await new LedgerRebuilder(fresh).RebuildAsync(id, Token))!.Version);
        await freshTransaction.CommitAsync(Token);
        await AssertCommittedAsync(provider, connection, id, 16, 3);
    }

    // Each rebuild saves; the second reads the first's old head, then waits on its lock. With the
    // state missing both insert it, and the second loses on its key.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SecondRebuild_FromTheSameHead_IsAStreamConflict(bool missing)
    {
        var (connection, id) = await SeedAsync(provider);
        if (missing)
            await ExecuteAsync(provider, connection, DeleteStateSql(provider));

        await using var first = Open(provider, connection);
        await using var second = Open(provider, connection);
        await using var firstTransaction = await first.Database.BeginTransactionAsync(Token);
        await using var secondTransaction = await second.Database.BeginTransactionAsync(Token);
        await new LedgerRebuilder(first).RebuildAsync(id, Token);
        var losing = new LedgerRebuilder(second).RebuildAsync(id, Token);
        await provider.WaitForBlockedSessionAsync(connection, Token);
        await firstTransaction.CommitAsync(Token);

        var failure = await Assert.ThrowsAnyAsync<DbUpdateException>(() => losing);

        Assert.True(
            EventStreamConflicts.IsStreamConflict(failure, new DatabaseUniqueViolations(provider)),
            Chain(failure)
        );
        await secondTransaction.RollbackAsync(Token);
        await AssertCommittedAsync(provider, connection, id);
    }
}
