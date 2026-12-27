using System.Data;

namespace Gloaming.CommandReceipts.Behaviour;

/// <summary>The isolation level that a store requires of the caller's transaction where a snapshot
/// could predate the previous holder's commit. A SQLite transaction can't: its store takes the
/// database's write lock before it reads, and has no level to refuse.</summary>
public abstract class ReceiptIsolationBehaviour(ReceiptHarness harness) : ReceiptProof(harness)
{
    private static readonly IsolationLevel[] Refused =
    [
        IsolationLevel.ReadUncommitted,
        IsolationLevel.RepeatableRead,
        IsolationLevel.Serializable,
        IsolationLevel.Snapshot,
    ];

    [Fact]
    public async Task Transaction_AtAnyLevelButReadCommitted_IsRejectedOnAcquire()
    {
        await using var connection = await H.OpenAsync(Token);
        await Assert.AllAsync(Refused, async level =>
        {
            var key = Key();
            await using var transaction = await connection.BeginTransactionAsync(level, Token);

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                H.Receipts.AcquireAsync(transaction, key, "input", Token)
            );

            // On the same connection and with the same key, only the isolation level differs.
            await transaction.RollbackAsync(Token);
            await using var accepted = await connection.BeginTransactionAsync(
                IsolationLevel.ReadCommitted,
                Token
            );
            Assert.Null(await H.Receipts.AcquireAsync(accepted, key, "input", Token));
        });
    }
}
