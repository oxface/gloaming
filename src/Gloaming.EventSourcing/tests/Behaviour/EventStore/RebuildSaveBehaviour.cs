using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using static Gloaming.EventSourcing.EventStoreBehaviour.RebuildConsumer;

namespace Gloaming.EventSourcing.EventStoreBehaviour;

// The rebuild saves its own repair inside the caller's transaction, so nothing can run between
// staging and saving.
public abstract class RebuildSaveBehaviour(TestDatabase provider)
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Rebuild_InTheCallerTransaction_IsSavedAndFollowsItsCommitOrRollback(
        bool missing,
        bool commit
    )
    {
        var (connection, id) = await DamagedAsync(missing);
        await using var database = Open(provider, connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);

        Assert.Equal(2, (await new LedgerRebuilder(database).RebuildAsync(id, Token))!.Version);

        // The repair is written and no longer tracked; the caller only ends the transaction.
        Assert.Empty(database.ChangeTracker.Entries());
        if (commit)
        {
            await transaction.CommitAsync(Token);
            await AssertCommittedAsync(provider, connection, id);
        }
        else
        {
            await transaction.RollbackAsync(Token);
            await AssertUnrepairedAsync(connection, missing);
        }
    }

    [Fact]
    public async Task Rebuild_WithTrackedEntities_IsRejectedBeforeAnyQuery()
    {
        var (connection, id) = await DamagedAsync(false);
        var commands = new CommandTrace();
        await using var database = Open(provider, connection, commands);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        // The rebuild saves everything the context tracks, so it refuses to start beside
        // other tracked entities.
        await database.Set<StoredEventRecord>().FirstAsync(Token);
        int observed = commands.Commands.Count;

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new LedgerRebuilder(database).RebuildAsync(id, Token)
        );

        Assert.Equal(observed, commands.Commands.Count);
        database.ChangeTracker.Clear();
        await new LedgerRebuilder(database).RebuildAsync(id, Token);
        await transaction.CommitAsync(Token);
        await AssertCommittedAsync(provider, connection, id);
    }

    [Fact]
    public async Task SecondRebuild_InTheSameContextAndTransaction_IsAccepted()
    {
        var (connection, id) = await DamagedAsync(false);
        await using var database = Open(provider, connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);

        await new LedgerRebuilder(database).RebuildAsync(id, Token);
        await new LedgerRebuilder(database).RebuildAsync(id, Token);

        await transaction.CommitAsync(Token);
        await AssertCommittedAsync(provider, connection, id);
    }

    // An append writes every column of the state row. On PostgreSQL EF sees no two JsonElement
    // values as equal, so there a rebuild writes the state too.
    [Fact]
    public async Task Rebuild_OfACorrectStateRow_DoesNotWriteItsRecordedTime()
    {
        var (connection, id) = await SeedAsync(provider);
        var commands = new CommandTrace();
        await using var database = Open(provider, connection, commands);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);

        await new LedgerRebuilder(database).RebuildAsync(id, Token);

        string[] updates = commands
            .Commands.Where(sql => sql.Contains("UPDATE ", StringComparison.Ordinal))
            .ToArray();
        // The header's new stamp shows that the save was traced.
        Assert.NotEmpty(updates);
        Assert.DoesNotContain(updates, sql =>
            sql.Contains(nameof(BalanceRow.RecordedAt), StringComparison.Ordinal)
        );
    }

    private async Task<(string Connection, Guid Id)> DamagedAsync(bool missing)
    {
        var seeded = await SeedAsync(provider);
        await ExecuteAsync(
            provider,
            seeded.Connection,
            missing ? DeleteStateSql(provider) : SetStateSql(provider, "[]")
        );
        return seeded;
    }

    private async Task AssertUnrepairedAsync(string connection, bool missing)
    {
        await using var verify = Open(provider, connection);
        var row = await verify.Set<BalanceRow>().SingleOrDefaultAsync(Token);
        if (missing)
            Assert.Null(row);
        else
            Assert.Equal("[]", Assert.IsType<BalanceRow>(row).State.GetRawText());
    }
}
