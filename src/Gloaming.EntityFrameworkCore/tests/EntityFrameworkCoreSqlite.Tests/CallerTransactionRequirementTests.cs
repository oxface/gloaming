using Gloaming.EntityFrameworkCore.Behaviour;
using Gloaming.EntityFrameworkCore.CapabilityAuthoring;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;

namespace Gloaming.EntityFrameworkCore.Sqlite.Tests;

// CallerTransactionBehaviour proves on every database what counts as ended; what a read that needs
// no transaction then does depends on no database, so SQLite is enough.
public sealed class CallerTransactionRequirementTests(SqliteFixture sqlite)
{
    private readonly SqliteDatabase _provider = new(sqlite);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Work_WithoutATransactionOrInAnOpenOne_IsAccepted()
    {
        string connection = await _provider.CreateDatabaseAsync(Token);
        await using var database = ProbeDatabase.Plain(_provider, connection);
        CallerTransaction.RequireOpenOrNone(database, "A probe read");

        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        CallerTransaction.RequireOpenOrNone(database, "A probe read");
    }

    [Fact]
    public async Task Work_AfterTheTransactionEndedUnderneathEf_IsRefusedByItsName()
    {
        string connection = await _provider.CreateDatabaseAsync(Token);
        await using var database = ProbeDatabase.Plain(_provider, connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        await transaction.GetDbTransaction().CommitAsync(Token);

        var refused = Assert.Throws<InvalidOperationException>(() =>
            CallerTransaction.RequireOpenOrNone(database, "A probe read")
        );

        Assert.Contains("A probe read", refused.Message);
    }
}
