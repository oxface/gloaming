using Gloaming.EventSourcing.EventStoreBehaviour;
using Gloaming.Tests.Infrastructure;
using static Gloaming.EventSourcing.EventStoreBehaviour.RebuildConsumer;

namespace Gloaming.EventSourcing.SqlServer.IntegrationTests;

// READ_COMMITTED_SNAPSHOT off: a repair's read waits for the open writer and captures what it
// committed, so the repairs that lose in VersionedReadRepairBehaviour succeed here.
public sealed class SqlServerLockingRepairTests(SqlServerFixture sqlServer)
{
    private readonly SqlServerDatabase _provider = new(sqlServer, readCommittedSnapshot: false);

    [Fact]
    public async Task Rebuild_BehindAnOpenAppend_WaitsAndReplaysItsHead()
    {
        var (connection, id) = await SeedAsync(_provider);
        await ExecuteAsync(_provider, connection, SetStateSql(_provider, """{"Amount":99}"""));
        await using var repair = Open(_provider, connection);
        await using var repairTransaction = await repair.Database.BeginTransactionAsync(Token);
        await using var writer = Open(_provider, connection);
        await using var transaction = await writer.Database.BeginTransactionAsync(Token);
        var store = new LedgerStore(writer);
        var ledger = (await store.GetForWritingAsync(id, cancellationToken: Token))!;
        ledger.Move(1);
        await store.AppendAsync(ledger, Token);
        await writer.SaveChangesAsync(Token);

        var repairing = new LedgerRebuilder(repair).RebuildAsync(id, Token);
        await _provider.WaitForBlockedSessionAsync(connection, Token);
        await transaction.CommitAsync(Token);

        Assert.Equal(3, (await repairing)!.Version);
        await repairTransaction.CommitAsync(Token);
        await AssertCommittedAsync(_provider, connection, id, 16, 3);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SecondRebuild_WhileTheFirstIsOpen_WaitsThenReplaysTheSameHead(bool missing)
    {
        var (connection, id) = await SeedAsync(_provider);
        if (missing)
            await ExecuteAsync(_provider, connection, DeleteStateSql(_provider));

        await using var first = Open(_provider, connection);
        await using var second = Open(_provider, connection);
        await using var firstTransaction = await first.Database.BeginTransactionAsync(Token);
        await using var secondTransaction = await second.Database.BeginTransactionAsync(Token);
        await new LedgerRebuilder(first).RebuildAsync(id, Token);

        var waiting = new LedgerRebuilder(second).RebuildAsync(id, Token);
        await _provider.WaitForBlockedSessionAsync(connection, Token);
        await firstTransaction.CommitAsync(Token);

        Assert.Equal(2, (await waiting)!.Version);
        await secondTransaction.CommitAsync(Token);
        await AssertCommittedAsync(_provider, connection, id);
    }
}
