using System.Transactions;

namespace Gloaming.CommandReceipts.TestSupport;

// The caller's transaction is explicit and not part of an ambient one, so what a store wrote on it
// would stay committed after the ambient transaction rolled back.
public abstract partial class ReceiptBehaviour
{
    [Fact]
    public async Task Transaction_BesideAnAmbientOneThatRollsBack_IsRejectedAndLeavesNoReceipt()
    {
        var key = Key();
        await using var connection = await H.OpenAsync(Token);
        await using var transaction = await H.BeginAsync(connection, Token);
        Exception? acquire;
        Exception? retain;
        using (new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
        {
            acquire = await Record.ExceptionAsync(() =>
                H.Receipts.AcquireAsync(transaction, key, "input", Token)
            );
            retain = await Record.ExceptionAsync(() =>
                H.Receipts.RetainAsync(transaction, key, "input", new(1, "result"), Token)
            );
            await transaction.CommitAsync(Token);
        }

        await AssertCountsAsync(0);
        Assert.IsType<InvalidOperationException>(acquire);
        Assert.IsType<InvalidOperationException>(retain);
    }
}
