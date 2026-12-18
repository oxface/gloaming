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

    /// <summary>Well-formed text every store keeps exactly, as input and as result.</summary>
    public static TheoryData<string> KeptText =>
        ["mixed", "replacement-character", "byte-order-mark", "trailing-space", "empty", "long"];

    [Theory]
    [MemberData(nameof(KeptText))]
    public async Task EqualAttemptsReplayTheRetainedResultExactlyAndChangedInputConflicts(
        string name
    )
    {
        string text = name switch
        {
            "mixed" => "consumer-owned \"text\" – ü \uD83D\uDE00",
            "replacement-character" => "x\uFFFD",
            "byte-order-mark" => "\uFEFFx",
            "trailing-space" => "x ",
            "empty" => "",
            _ => string.Concat(Enumerable.Repeat("é\uD83D\uDE00", 3000)),
        };
        var key = Key();
        var original = new CommandReceiptContent(17, text);

        Assert.Null(await ExecuteAsync(key, text, original));
        var replayed = await ExecuteAsync(key, text, new(1, "second"));
        Assert.Equal(17, replayed?.FormatVersion);
        Assert.Equal(text, replayed?.Payload);
        await Assert.ThrowsAsync<CommandReceiptConflictException>(() =>
            ExecuteAsync(key, text + "x", new(1, "changed"))
        );
        await AssertCountsAsync(1);
    }

    /// <summary>Text no store keeps exactly: PostgreSQL text can't hold NUL, Npgsql refuses an
    /// unpaired surrogate, and SqlClient and Microsoft.Data.Sqlite replace it with U+FFFD.</summary>
    public static TheoryData<string> UnstorableText =>
        ["nul", "unpaired-high", "unpaired-low", "reversed-pair"];

    [Theory]
    [MemberData(nameof(UnstorableText))]
    public async Task InputNoStoreKeepsExactlyIsRefusedBeforeExecution(string name)
    {
        string input = Unstorable(name);
        var key = Key();
        await using (var connection = await H.OpenAsync(Token))
        {
            await using var transaction = await H.BeginAsync(connection, Token);
            AssertRefused(
                "input",
                await Assert.ThrowsAsync<ArgumentException>(() =>
                    H.Receipts.AcquireAsync(transaction, key, input, Token)
                )
            );
            AssertRefused(
                "input",
                await Assert.ThrowsAsync<ArgumentException>(() =>
                    H.Receipts.RetainAsync(transaction, key, input, new(1, "result"), Token)
                )
            );
            await transaction.CommitAsync(Token);
        }

        await AssertCountsAsync(0);
        Assert.Null(await ExecuteAsync(key, "input", new(1, "executed")));
    }

    [Theory]
    [MemberData(nameof(UnstorableText))]
    public async Task AResultNoStoreKeepsExactlyIsRefusedBeforeStorage(string name)
    {
        var key = Key();
        await using (var connection = await H.OpenAsync(Token))
        {
            await using var transaction = await H.BeginAsync(connection, Token);
            Assert.Null(await H.Receipts.AcquireAsync(transaction, key, "input", Token));
            await InsertEffectAsync(transaction);
            AssertRefused(
                "payload",
                Assert.Throws<ArgumentException>(() =>
                    new CommandReceiptContent(1, Unstorable(name))
                )
            );
            // The caller disposes the transaction instead of committing it.
        }

        await AssertCountsAsync(0);
        Assert.Null(await ExecuteAsync(key, "input", new(1, "executed")));
    }

    [Fact]
    public async Task OwnerRemovalOfAReceiptReopensItsKey()
    {
        var key = Key();
        Assert.Null(await ExecuteAsync(key, "input", new(1, "first")));
        Assert.Equal(
            new CommandReceiptContent(1, "first"),
            await ExecuteAsync(key, "input", new(1, "replay"))
        );

        // A deliberate owner action outside the store's append-only contract.
        await using (var connection = await H.OpenAsync(Token))
        {
            await using var remove = connection.CreateCommand();
            remove.CommandText = $"DELETE FROM {H.ReceiptTable} WHERE scope_key = 'tenant-a'";
            Assert.Equal(1, await remove.ExecuteNonQueryAsync(Token));
        }

        Assert.Null(await ExecuteAsync(key, "input", new(1, "again")));
        Assert.Equal(2, await CountAsync(Effects));
        Assert.Equal(1, await CountAsync(H.ReceiptTable));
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
            Assert.Null(await H.Receipts.AcquireAsync(transaction, key, "input", Token));
            if (retained)
            {
                await InsertEffectAsync(transaction);
                await H.Receipts.RetainAsync(
                    transaction,
                    key,
                    "input",
                    new(1, "rolled back"),
                    Token
                );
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

    [Fact]
    public async Task AcquireAndRetainRefuseACompletedTransaction()
    {
        await using var connection = await H.OpenAsync(Token);
        var transaction = await H.BeginAsync(connection, Token);
        await transaction.CommitAsync(Token);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            H.Receipts.AcquireAsync(transaction, Key(), "input", Token)
        );
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            H.Receipts.RetainAsync(transaction, Key(), "input", new(1, "result"), Token)
        );
        await transaction.DisposeAsync();
        await AssertCountsAsync(0);
    }

    /// <summary>A new key in one scope and operation.</summary>
    protected static CommandReceiptKey Key() => new("tenant-a", "publish", Guid.NewGuid());

    /// <summary>The text an <see cref="UnstorableText"/> case names. Theory data carries only the
    /// name, so the test data itself stays well-formed.</summary>
    protected static string Unstorable(string name) =>
        name switch
        {
            "nul" => "in\0put",
            "unpaired-high" => "input\uD800",
            "unpaired-low" => "\uDC00input",
            _ => "input\uDC00\uD800",
        };

    /// <summary>Asserts the shared receipt text rule refused the named parameter.</summary>
    protected static void AssertRefused(string parameter, ArgumentException error)
    {
        Assert.Equal(parameter, error.ParamName);
        Assert.Equal(
            new ArgumentException(
                "Receipt text must be well-formed UTF-16 and contain no NUL.",
                parameter
            ).Message,
            error.Message
        );
    }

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
        var retained = await H.Receipts.AcquireAsync(transaction, key, input, Token);
        if (retained is null)
        {
            await InsertEffectAsync(transaction);
            await H.Receipts.RetainAsync(transaction, key, input, result, Token);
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
