using Gloaming.Agents.Behaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Agents.Sqlite.Tests;

// EF begins IMMEDIATE transactions, which keep every other writer out. Only a deferred one that the
// application begins itself can have an older view, in a database with a write-ahead log, as EF
// creates it.
public sealed class SqliteOlderViewTests(SqliteFixture sqlite)
    : TranscriptRemovalProof(new SqliteDatabase(sqlite))
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Append_FromAnOlderViewOfTheConversation_IsRefused(bool removes)
    {
        var refused = await RefuseAppendFromAnOlderViewAsync(
            async database =>
            {
                await database.Database.OpenConnectionAsync(Token);
                var connection = (SqliteConnection)database.Database.GetDbConnection();
                return (
                    await database.Database.UseTransactionAsync(
                        connection.BeginTransaction(deferred: true),
                        Token
                    )
                )!;
            },
            database => database.Database.BeginTransactionAsync(Token),
            removes
        );

        // SQLITE_BUSY_SNAPSHOT
        Assert.Equal(
            517,
            Assert.IsType<SqliteException>(refused.GetBaseException()).SqliteExtendedErrorCode
        );
    }
}
