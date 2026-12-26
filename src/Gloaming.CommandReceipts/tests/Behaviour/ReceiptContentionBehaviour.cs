namespace Gloaming.CommandReceipts.Behaviour;

/// <summary>What several attempts on one key see of each other. Each opens a session of its own, so a
/// database setting that changes what one session sees of another's work, or when it waits, is
/// proved by deriving this class again.</summary>
public abstract class ReceiptContentionBehaviour(ReceiptHarness harness) : ReceiptProof(harness)
{
    [Fact]
    public async Task ConcurrentAttempts_OnOneKey_ExecuteOnceAndAllReturnThatResult()
    {
        const int attempts = 8;
        var key = Key();
        int executions = 0;
        var results = await Task.WhenAll(
            Enumerable
                .Range(0, attempts)
                .Select(_ =>
                    Task.Run(
                        async () =>
                        {
                            await using var connection = await H.OpenAsync(Token);
                            await using var transaction = await H.BeginAsync(connection, Token);
                            var retained = await H.Receipts.AcquireAsync(
                                transaction,
                                key,
                                "input",
                                Token
                            );
                            if (retained is null)
                            {
                                Interlocked.Increment(ref executions);
                                await InsertEffectAsync(transaction);
                                // Hold the key while the other attempts queue behind it.
                                await Task.Delay(50, Token);
                                retained = new(1, "order-42");
                                await H.Receipts.RetainAsync(
                                    transaction,
                                    key,
                                    "input",
                                    retained,
                                    Token
                                );
                            }

                            await transaction.CommitAsync(Token);
                            return retained;
                        },
                        Token
                    )
                )
        );

        Assert.Equal(1, executions);
        Assert.All(results, result =>
            Assert.Equal(new CommandReceiptContent(1, "order-42"), result)
        );
        await AssertCountsAsync(1);
    }

    [Fact]
    public async Task WaitingAttempt_WhenTheHolderCommits_ReplaysTheHolderResult()
    {
        var key = Key();
        var held = new CommandReceiptContent(3, "held");
        await using var connection = await H.OpenAsync(Token);
        await using var transaction = await H.BeginAsync(connection, Token);
        Assert.Null(await H.Receipts.AcquireAsync(transaction, key, "input", Token));
        await InsertEffectAsync(transaction);
        await H.Receipts.RetainAsync(transaction, key, "input", held, Token);

        // Microsoft.Data.Sqlite's async calls complete synchronously, so start the competitor on
        // the pool rather than on this thread.
        var competing = Task.Run(() => ExecuteAsync(key, "input", new(1, "competitor")), Token);
        await H.WaitForLockWaiterAsync(Token);
        Assert.False(competing.IsCompleted);
        await transaction.CommitAsync(Token);

        Assert.Equal(held, await competing);
        await AssertCountsAsync(1);
    }
}
