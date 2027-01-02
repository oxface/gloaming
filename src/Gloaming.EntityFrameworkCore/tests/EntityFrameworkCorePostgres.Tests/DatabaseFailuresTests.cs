using System.Data;
using Gloaming.EntityFrameworkCore.Behaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Gloaming.EntityFrameworkCore.Postgres.Tests;

// The failures as PostgreSQL raises them and Npgsql reports them during a save.
public sealed class DatabaseFailuresTests(PostgreSqlFixture postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private readonly PostgreSqlDatabase _provider = new(postgres);

    [Fact]
    public async Task SerializationFailure_OfASave_IsRecognizedThroughAWrapper()
    {
        var (connection, id, _) = await SeedAsync();
        await using var losing = ProbeDatabase.Plain(_provider, connection);
        await using var transaction = await losing.Database.BeginTransactionAsync(
            IsolationLevel.RepeatableRead,
            Token
        );
        var row = await losing.Set<ProbeRow>().SingleAsync(item => item.Id == id, Token);
        await using (var winning = ProbeDatabase.Plain(_provider, connection))
            await RenameAsync(winning, id, "winner");

        row.Name = "loser";
        var failure = await Assert.ThrowsAnyAsync<DbUpdateException>(() =>
            losing.SaveChangesAsync(Token)
        );

        AssertRecognized(failure, PostgresErrorCodes.SerializationFailure);
    }

    [Fact]
    public async Task Deadlock_OfTwoSaves_IsRecognizedThroughAWrapper()
    {
        var (connection, first, second) = await SeedAsync();
        await using var one = ProbeDatabase.Plain(_provider, connection);
        await using var two = ProbeDatabase.Plain(_provider, connection);
        await using var oneTransaction = await one.Database.BeginTransactionAsync(Token);
        await using var twoTransaction = await two.Database.BeginTransactionAsync(Token);
        // The later waiter closes the cycle, so with these timeouts it is always the victim.
        await one.Database.ExecuteSqlAsync($"SET LOCAL deadlock_timeout = '1min'", Token);
        await two.Database.ExecuteSqlAsync($"SET LOCAL deadlock_timeout = '100ms'", Token);
        await RenameAsync(one, first, "one");
        await RenameAsync(two, second, "two");
        var waiting = RenameAsync(one, second, "one");
        DbUpdateException failure;
        try
        {
            await _provider.WaitForBlockedSessionAsync(connection, Token);
            failure = await Assert.ThrowsAnyAsync<DbUpdateException>(() =>
                RenameAsync(two, first, "two")
            );
        }
        finally
        {
            // The other save waits for a lock of this transaction, so release it and let that save end
            // before anything is asserted or disposed. Its own failure must not replace an earlier one.
            await twoTransaction.DisposeAsync();
            await Task.WhenAny(waiting);
        }

        await waiting;
        AssertRecognized(failure, PostgresErrorCodes.DeadlockDetected);
    }

    private static void AssertRecognized(DbUpdateException failure, string sqlState)
    {
        // Why an application needs the check: EF's type alone says that a version was stale.
        Assert.IsType<DbUpdateConcurrencyException>(failure);
        Assert.Equal(
            sqlState,
            Assert.IsType<PostgresException>(failure.GetBaseException()).SqlState
        );
        Assert.True(DatabaseFailures.IsSerializationFailureOrDeadlock(failure));
        Assert.True(
            DatabaseFailures.IsSerializationFailureOrDeadlock(
                new InvalidOperationException("wrapper", failure)
            )
        );
    }

    private async Task<(string Connection, Guid First, Guid Second)> SeedAsync()
    {
        string connection = await ProbeDatabase.CreateAsync(_provider, Token);
        var first = new ProbeRow { Id = Guid.NewGuid(), Name = "first" };
        var second = new ProbeRow { Id = Guid.NewGuid(), Name = "second" };
        await using var database = ProbeDatabase.Plain(_provider, connection);
        database.AddRange(first, second);
        await database.SaveChangesAsync(Token);
        return (connection, first.Id, second.Id);
    }

    private static async Task RenameAsync(ProbeDatabase database, Guid id, string name)
    {
        var row = await database.Set<ProbeRow>().SingleAsync(item => item.Id == id, Token);
        row.Name = name;
        await database.SaveChangesAsync(Token);
    }
}
