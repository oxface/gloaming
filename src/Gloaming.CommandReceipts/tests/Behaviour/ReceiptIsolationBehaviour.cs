using System.Data;

namespace Gloaming.CommandReceipts.Behaviour;

/// <summary>The isolation level that a store requires of the caller's transaction where a snapshot
/// could predate the previous holder's commit. A SQLite transaction can't: its store takes the
/// database's write lock before it reads, and has no level to refuse.</summary>
public abstract class ReceiptIsolationBehaviour(ReceiptHarness harness) : ReceiptProof(harness)
{
    /// <summary>A statement after which the database accepts a transaction at the snapshot
    /// level.</summary>
    protected abstract string AllowSnapshotSql { get; }

    [Fact]
    public async Task Transaction_AtAnyLevelButReadCommitted_IsRejectedOnAcquire()
    {
        await using var connection = await H.OpenAsync(Token);
        await using (var allow = connection.CreateCommand())
        {
            allow.CommandText = AllowSnapshotSql;
            await allow.ExecuteNonQueryAsync(Token);
        }

        foreach (
            var level in new[]
            {
                IsolationLevel.ReadUncommitted,
                IsolationLevel.RepeatableRead,
                IsolationLevel.Serializable,
                IsolationLevel.Snapshot,
            }
        )
        {
            await using var transaction = await connection.BeginTransactionAsync(level, Token);
            var refusal = await Record.ExceptionAsync(() =>
                H.Receipts.AcquireAsync(transaction, Key(), "input", Token)
            );
            Assert.True(refusal is InvalidOperationException, $"{level} gave {refusal}");
        }

        // On the same connection, only the isolation level differs.
        await using var accepted = await connection.BeginTransactionAsync(
            IsolationLevel.ReadCommitted,
            Token
        );
        Assert.Null(await H.Receipts.AcquireAsync(accepted, Key(), "input", Token));
    }
}
