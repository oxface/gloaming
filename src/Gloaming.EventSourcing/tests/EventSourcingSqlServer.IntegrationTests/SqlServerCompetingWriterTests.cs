using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.EventSourcing.TestSupport;
using Gloaming.Tests.Infrastructure;
using static Gloaming.EventSourcing.TestSupport.RebuildConsumer;

namespace Gloaming.EventSourcing.SqlServer.IntegrationTests;

// The shared competing-writer proofs, plus the classification limit SqlClient sets.
public sealed class SqlServerCompetingWriterTests(SqlServerFixture sqlServer)
    : CompetingWriterTests(new SqlServerDatabase(sqlServer))
{
    // SqlClient leaves DbException.SqlState null, so only the database's own rule recognizes a
    // lost insert here (docs/compatibility.md).
    [Fact]
    public async Task ALosingCreatorIsNotAStreamConflictWithoutAClassifier()
    {
        var failure = await LoseCreationAsync();

        Assert.False(EventStreamConflicts.IsStreamConflict(failure), Chain(failure));
    }
}

public sealed class SqlServerLockingCompetingWriterTests(SqlServerFixture sqlServer)
    : CompetingWriterTests(new SqlServerDatabase(sqlServer, readCommittedSnapshot: false));

// READ_COMMITTED_SNAPSHOT off: a repair's read waits for the open writer and captures what it
// committed, so the repairs that lose in VersionedReadRepairTests succeed here.
public sealed class SqlServerLockingRepairTests(SqlServerFixture sqlServer)
{
    private readonly SqlServerDatabase provider = new(sqlServer, readCommittedSnapshot: false);

    [Fact]
    public async Task ARepairWaitsForAnOpenAppendAndReplaysItsHead()
    {
        var (connection, id) = await SeedAsync(provider);
        await ExecuteAsync(provider, connection, SetStateSql(provider, """{"Amount":99}"""));
        await using var repair = Open(provider, connection);
        await using var repairTransaction = await repair.Database.BeginTransactionAsync(Token);
        await using var writer = Open(provider, connection);
        await using var transaction = await writer.Database.BeginTransactionAsync(Token);
        var store = new LedgerStore(writer);
        var ledger = (await store.GetForWritingAsync(id, cancellationToken: Token))!;
        ledger.Move(1);
        await store.AppendAsync(ledger, Token);
        await writer.SaveChangesAsync(Token);

        var repairing = new LedgerRebuilder(repair).RebuildAsync(id, Token);
        await provider.WaitForBlockedSessionAsync(connection, Token);
        await transaction.CommitAsync(Token);

        Assert.Equal(3, (await repairing)!.Version);
        await repairTransaction.CommitAsync(Token);
        await AssertCommittedAsync(provider, connection, id, 16, 3);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASecondRepairWaitsForTheFirstAndFindsItsHead(bool missing)
    {
        var (connection, id) = await SeedAsync(provider);
        if (missing)
            await ExecuteAsync(provider, connection, DeleteStateSql(provider));

        await using var first = Open(provider, connection);
        await using var second = Open(provider, connection);
        await using var firstTransaction = await first.Database.BeginTransactionAsync(Token);
        await using var secondTransaction = await second.Database.BeginTransactionAsync(Token);
        await new LedgerRebuilder(first).RebuildAsync(id, Token);

        var waiting = new LedgerRebuilder(second).RebuildAsync(id, Token);
        await provider.WaitForBlockedSessionAsync(connection, Token);
        await firstTransaction.CommitAsync(Token);

        Assert.Equal(2, (await waiting)!.Version);
        await secondTransaction.CommitAsync(Token);
        await AssertCommittedAsync(provider, connection, id);
    }
}
