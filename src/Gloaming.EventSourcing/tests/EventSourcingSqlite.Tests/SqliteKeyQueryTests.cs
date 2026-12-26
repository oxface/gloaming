using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.EventSourcing.EventStoreBehaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.EventSourcing.Sqlite.Tests;

public sealed class SqliteKeyQueryTests(SqliteFixture sqlite)
    : KeyQueryBehaviour(new SqliteDatabase(sqlite))
{
    // No stored row has a null key, whatever the database, so one database proves it.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NullKeyComponent_OnAnInlineStateOrHistoryRead_IsRejectedWithoutTracking(
        bool history
    )
    {
        string connection = await Provider.CreateDatabaseAsync(Token);
        var options = Provider
            .Use(new DbContextOptionsBuilder<QueryDatabase>(), connection)
            .Options;
        await using var database = new QueryDatabase(options, Provider);
        await database.Database.EnsureCreatedAsync(Token);
        var incomplete = Stream(null!, Guid.NewGuid());
        if (history)
            await Assert.ThrowsAsync<ArgumentException>(() =>
                new HistoryReader(database).ReadAsync(incomplete, cancellationToken: Token)
            );
        else
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                new InlineStateReader<StreamRow, StateRow>(database).ReadAsync(incomplete, Token)
            );

        Assert.Empty(database.ChangeTracker.Entries());
    }
}
