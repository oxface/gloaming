using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Gloaming.EventReactions.Behaviour;

// The caller's transaction was committed underneath EF, which keeps it as the context's current
// one.
public abstract class EndedTransactionBehaviour(TestDatabase provider) : SaveProof(provider)
{
    [Fact]
    public async Task PendingEvents_AfterTheTransactionEndedUnderneathEf_AreRejectedOnSaveBeforeAnyReaction()
    {
        string connection = await SetupAsync();
        await using var operation = new Scenario(Provider, connection);
        await using var transaction = await operation.Context.Database.BeginTransactionAsync(Token);
        await operation.SubmitAsync(First, Token);
        await transaction.GetDbTransaction().CommitAsync(Token);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            operation.Context.SaveChangesAsync(Token)
        );

        // A reaction would have taken the event and added a receipt.
        Assert.Equal(1, operation.PendingCount);
        Assert.Empty(operation.Context.Receipts.Local);
        await AssertStateAsync(connection, false, 0, 1, 0);
    }
}
