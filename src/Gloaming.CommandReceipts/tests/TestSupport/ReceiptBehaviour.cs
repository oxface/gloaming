using System.Data.Common;

namespace Gloaming.CommandReceipts.TestSupport;

/// <summary>The receipt behaviour every database store must show. A database suite derives this
/// class once per harness; xUnit runs the inherited facts in the deriving assembly.</summary>
public abstract class ReceiptBehaviour(ReceiptHarness harness) : IAsyncLifetime
{
    /// <summary>The table each executed business decision writes one row to.</summary>
    protected const string Effects = "effects";

    /// <summary>The database suite's harness.</summary>
    protected ReceiptHarness H { get; } = harness;

    /// <summary>The running test's cancellation token.</summary>
    protected static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <inheritdoc />
    public async ValueTask InitializeAsync() => await H.CreateDatabaseAsync(Token);

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);
        return H.DisposeAsync();
    }

    [Fact]
    public async Task ConcurrentAttemptsOnOneKeyExecuteOnceAndAllReturnItsResult()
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
                            var retained = await H.AcquireAsync(transaction, key, "input", Token);
                            if (retained is null)
                            {
                                Interlocked.Increment(ref executions);
                                await InsertEffectAsync(transaction);
                                // Hold the key while the other attempts queue behind it.
                                await Task.Delay(50, Token);
                                retained = new(1, "order-42");
                                await H.RetainAsync(transaction, key, "input", retained, Token);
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
    public async Task EqualAttemptsReplayTheRetainedResultAndChangedInputConflicts()
    {
        var key = Key();
        var original = new CommandReceiptContent(17, "consumer-owned \"text\" – ü 😀");

        Assert.Null(await ExecuteAsync(key, "canonical-v1", original));
        Assert.Equal(original, await ExecuteAsync(key, "canonical-v1", new(1, "second")));
        await Assert.ThrowsAsync<CommandReceiptConflictException>(() =>
            ExecuteAsync(key, "canonical-v2", new(1, "changed"))
        );
        await AssertCountsAsync(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RollingBackLeavesTheKeyUnclaimed(bool retained)
    {
        var key = Key();
        await using (var connection = await H.OpenAsync(Token))
        {
            await using var transaction = await H.BeginAsync(connection, Token);
            Assert.Null(await H.AcquireAsync(transaction, key, "input", Token));
            if (retained)
            {
                await InsertEffectAsync(transaction);
                await H.RetainAsync(transaction, key, "input", new(1, "rolled back"), Token);
            }

            await transaction.RollbackAsync(Token);
        }

        await AssertCountsAsync(0);
        Assert.Null(await ExecuteAsync(key, "input", new(1, "executed")));
        await AssertCountsAsync(1);
    }

    [Fact]
    public async Task KeyTextIsOrdinalAndScopeAndOperationAreIndependent()
    {
        Guid id = Guid.NewGuid();
        CommandReceiptKey[] keys =
        [
            new("Tenant", "publish", id),
            new("tenant", "publish", id),
            new("Tenant", "Publish", id),
            new("\u00e9", "publish", id),
            new("e\u0301", "publish", id),
        ];

        foreach (var key in keys)
            Assert.Null(await ExecuteAsync(key, "input", new(1, key.ScopeKey + key.Operation)));

        foreach (var key in keys)
            Assert.Equal(
                new CommandReceiptContent(1, key.ScopeKey + key.Operation),
                await ExecuteAsync(key, "input", new(1, "again"))
            );

        await AssertCountsAsync(keys.Length);
    }

    [Fact]
    public async Task AWaitingAttemptReplaysTheResultItsHolderCommits()
    {
        var key = Key();
        var held = new CommandReceiptContent(3, "held");
        await using var connection = await H.OpenAsync(Token);
        await using var transaction = await H.BeginAsync(connection, Token);
        Assert.Null(await H.AcquireAsync(transaction, key, "input", Token));
        await InsertEffectAsync(transaction);
        await H.RetainAsync(transaction, key, "input", held, Token);

        // Microsoft.Data.Sqlite's async calls complete synchronously, so start the competitor on
        // the pool rather than on this thread.
        var competing = Task.Run(() => ExecuteAsync(key, "input", new(1, "competitor")), Token);
        await H.WaitForLockWaiterAsync(Token);
        Assert.False(competing.IsCompleted);
        await transaction.CommitAsync(Token);

        Assert.Equal(held, await competing);
        await AssertCountsAsync(1);
    }

    [Fact]
    public async Task AcquireAndRetainRefuseACompletedTransaction()
    {
        await using var connection = await H.OpenAsync(Token);
        var transaction = await H.BeginAsync(connection, Token);
        await transaction.CommitAsync(Token);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            H.AcquireAsync(transaction, Key(), "input", Token)
        );
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            H.RetainAsync(transaction, Key(), "input", new(1, "result"), Token)
        );
        await transaction.DisposeAsync();
        await AssertCountsAsync(0);
    }

    /// <summary>A new key in one scope and operation.</summary>
    protected static CommandReceiptKey Key() => new("tenant-a", "publish", Guid.NewGuid());

    /// <summary>One consumer operation in its own transaction: acquire, then replay the
    /// retained result or write one effect and retain <paramref name="result"/>. Returns the
    /// retained result, or null when it executed.</summary>
    protected async Task<CommandReceiptContent?> ExecuteAsync(
        CommandReceiptKey key,
        string input,
        CommandReceiptContent result
    )
    {
        await using var connection = await H.OpenAsync(Token);
        await using var transaction = await H.BeginAsync(connection, Token);
        var retained = await H.AcquireAsync(transaction, key, input, Token);
        if (retained is null)
        {
            await InsertEffectAsync(transaction);
            await H.RetainAsync(transaction, key, input, result, Token);
        }

        await transaction.CommitAsync(Token);
        return retained;
    }

    /// <summary>Writes one business effect on the caller's transaction.</summary>
    protected static async Task InsertEffectAsync(DbTransaction transaction)
    {
        await using var command = transaction.Connection!.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"INSERT INTO {Effects} (id) VALUES (@id)";
        var id = command.CreateParameter();
        id.ParameterName = "id";
        id.Value = Guid.NewGuid().ToString("D");
        command.Parameters.Add(id);
        await command.ExecuteNonQueryAsync(Token);
    }

    /// <summary>Asserts the committed effect and receipt counts.</summary>
    protected async Task AssertCountsAsync(long expected)
    {
        Assert.Equal(expected, await CountAsync(Effects));
        Assert.Equal(expected, await CountAsync(H.ReceiptTable));
    }

    /// <summary>Counts a table's committed rows from a new connection.</summary>
    protected async Task<long> CountAsync(string table)
    {
        await using var connection = await H.OpenAsync(Token);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT COUNT(*) FROM {table}";
        return Convert.ToInt64(
            await command.ExecuteScalarAsync(Token),
            System.Globalization.CultureInfo.InvariantCulture
        );
    }
}
