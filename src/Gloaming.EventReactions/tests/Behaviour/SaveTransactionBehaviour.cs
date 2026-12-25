using Gloaming.Tests.Infrastructure;

namespace Gloaming.EventReactions.Behaviour;

// The package runs no SQL, so SaveBehaviour needs one database. Whether another session sees what a
// save with reactions wrote is the server's answer, so this case runs on one.
public abstract class SaveTransactionBehaviour(TestDatabase provider) : SaveProof(provider)
{
    [Fact]
    public async Task CallerTransaction_AfterASaveWithReactions_IsNotCommitted()
    {
        string connection = await SetupAsync();
        await using var operation = new Scenario(Provider, connection);
        await using var transaction = await operation.Context.Database.BeginTransactionAsync(Token);
        await operation.SubmitAsync(First, Token);
        await operation.Context.SaveChangesAsync(Token);
        Assert.Same(transaction, operation.Context.Database.CurrentTransaction);
        await AssertStateAsync(connection, false, 0, 1, 0);
        await transaction.RollbackAsync(CancellationToken.None);
        await AssertStateAsync(connection, false, 0, 1, 0);
    }
}
