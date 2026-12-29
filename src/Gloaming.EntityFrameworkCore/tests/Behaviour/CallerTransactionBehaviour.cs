using System.Data;
using Gloaming.EntityFrameworkCore.CapabilityAuthoring;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Gloaming.EntityFrameworkCore.Behaviour;

// What each driver still tells of a transaction that ended underneath EF; each database suite
// derives it once.
public abstract class CallerTransactionBehaviour(TestDatabase provider)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(IsolationLevel.ReadCommitted)]
    [InlineData(IsolationLevel.Serializable)]
    public async Task OpenTransaction_AtReadCommittedOrSerializable_IsFoundUntilEfEndsIt(
        IsolationLevel level
    )
    {
        string connection = await provider.CreateDatabaseAsync(Token);
        await using var database = ProbeDatabase.Plain(provider, connection);
        Assert.Null(CallerTransaction.FindOpen(database));

        await using var transaction = await database.Database.BeginTransactionAsync(level, Token);
        Assert.Same(transaction, CallerTransaction.FindOpen(database));

        await transaction.CommitAsync(Token);
        Assert.Null(CallerTransaction.FindOpen(database));
    }

    [Theory]
    [InlineData("commit")]
    [InlineData("rollback")]
    [InlineData("dispose")]
    [InlineData("close")]
    [InlineData("reopen")]
    public async Task NativelyEndedTransaction_StillCurrentInEf_IsNotFound(string ending)
    {
        string connection = await provider.CreateDatabaseAsync(Token);
        await using var database = ProbeDatabase.Plain(provider, connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        var native = transaction.GetDbTransaction();
        var session = database.Database.GetDbConnection();
        switch (ending)
        {
            case "commit":
                await native.CommitAsync(Token);
                break;
            case "rollback":
                await native.RollbackAsync(Token);
                break;
            case "dispose":
                await native.DisposeAsync();
                break;
            default:
                await session.CloseAsync();
                break;
        }

        if (ending == "reopen")
            await session.OpenAsync(Token);

        Assert.Same(transaction, database.Database.CurrentTransaction);
        Assert.Null(CallerTransaction.FindOpen(database));
    }

    [Theory]
    [InlineData("commit")]
    [InlineData("rollback")]
    [InlineData("dispose")]
    public async Task NativelyEndedTransaction_AskedToBeJoined_IsRefusedAndLeavesTheContext(
        string ending
    )
    {
        string connection = await provider.CreateDatabaseAsync(Token);
        await using var database = ProbeDatabase.Plain(provider, connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        var native = transaction.GetDbTransaction();
        if (ending == "commit")
            await native.CommitAsync(Token);
        else if (ending == "rollback")
            await native.RollbackAsync(Token);
        else
            await native.DisposeAsync();

        await using var joined = ProbeDatabase.Plain(provider, connection);
        var own = joined.Database.GetDbConnection();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CallerTransaction.JoinAsync(joined, native, Token)
        );

        Assert.Same(own, joined.Database.GetDbConnection());
    }

    // The factory is the application's code that runs between the caller's check and the join.
    [Theory]
    [InlineData("commit")]
    [InlineData("rollback")]
    public async Task Transaction_EndedWhileTheContextIsCreated_IsRefusedAndTheContextDisposed(
        string ending
    )
    {
        string connection = await provider.CreateDatabaseAsync(Token);
        await using var database = ProbeDatabase.Plain(provider, connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        var native = transaction.GetDbTransaction();
        var contexts = new EndingFactory(
            () => ending == "commit" ? native.CommitAsync(Token) : native.RollbackAsync(Token),
            () => ProbeDatabase.Plain(provider, connection)
        );

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CallerTransaction.CreateContextAsync(contexts, database, Token)
        );

        Assert.Throws<ObjectDisposedException>(() => contexts.Created!.ChangeTracker);
    }

    private sealed class EndingFactory(Func<Task> end, Func<ProbeDatabase> create)
        : IDbContextFactory<ProbeDatabase>
    {
        public ProbeDatabase? Created { get; private set; }

        public ProbeDatabase CreateDbContext() => throw new NotSupportedException();

        public async Task<ProbeDatabase> CreateDbContextAsync(CancellationToken cancellationToken)
        {
            await end();
            return Created = create();
        }
    }
}
