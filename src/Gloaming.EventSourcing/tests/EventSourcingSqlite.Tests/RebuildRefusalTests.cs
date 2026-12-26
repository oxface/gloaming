using Gloaming.Events.History;
using Gloaming.EventSourcing.EventStoreBehaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using static Gloaming.EventSourcing.EventStoreBehaviour.RebuildConsumer;

namespace Gloaming.EventSourcing.Sqlite.Tests;

// Rebuilds refused before they query, or for what a consumer's reader or Rehydrate returned.
public sealed class RebuildRefusalTests(SqliteFixture sqlite)
{
    private readonly SqliteDatabase _provider = new(sqlite);

    [Fact]
    public async Task Rebuild_WithoutATransaction_IsRejectedBeforeAnyQuery()
    {
        var (connection, id) = await SeedAsync(_provider);
        await ExecuteAsync(_provider, connection, SetStateSql(_provider, "[]"));
        var commands = new CommandTrace();
        await using var database = Open(_provider, connection, commands);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new LedgerRebuilder(database).RebuildAsync(id, Token)
        );

        Assert.Empty(commands.Commands);
        await using var verify = Open(_provider, connection);
        var row = await verify.Set<BalanceRow>().SingleAsync(Token);
        Assert.Equal("[]", row.State.GetRawText());
    }

    [Theory]
    [InlineData("gap")]
    [InlineData("order")]
    [InlineData("duplicate")]
    [InlineData("regression")]
    [InlineData("tail")]
    [InlineData("extra")]
    [InlineData("time")]
    [InlineData("offset")]
    [InlineData("identity")]
    [InlineData("version")]
    [InlineData("null")]
    [InlineData("pending")]
    public async Task InvalidReplay_FromAFaultyReaderOrRehydrate_IsRejectedWithoutTracking(
        string fault
    )
    {
        var (connection, id) = await SeedAsync(_provider);
        await using var database = Open(_provider, connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        var action = () => new LedgerRebuilder(database, fault).RebuildAsync(id, Token);
        if (fault == "null")
            await Assert.ThrowsAsync<ArgumentNullException>(action);
        else if (fault is "gap" or "order" or "duplicate" or "regression" or "tail" or "extra")
        {
            var exception = await Assert.ThrowsAsync<EventHistoryException>(action);
            Assert.Equal(
                fault switch
                {
                    "regression" => EventHistoryFailure.RecordedTimeRegression,
                    "tail" or "extra" => EventHistoryFailure.RangeMismatch,
                    _ => EventHistoryFailure.UnexpectedVersion,
                },
                exception.Reason
            );
        }
        else
            await Assert.ThrowsAsync<InvalidDataException>(action);
        Assert.Empty(database.ChangeTracker.Entries());
        await transaction.RollbackAsync(Token);
        await AssertCommittedAsync(_provider, connection, id);
    }
}
