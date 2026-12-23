using System.Data.Common;
using System.Text;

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

    /// <summary>Well-formed text every store keeps exactly, as input and as result.</summary>
    public static TheoryData<string> KeptText =>
        ["mixed", "replacement-character", "byte-order-mark", "trailing-space", "empty", "long"];

    [Theory]
    [MemberData(nameof(KeptText))]
    public async Task RetainedResult_ForEqualOrChangedInput_IsReplayedIfEqualAndConflictsIfChanged(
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
    /// unpaired surrogate, and SqlClient and Microsoft.Data.Sqlite replace it with
    /// U+FFFD.</summary>
    public static TheoryData<string> UnstorableText =>
        ["nul", "unpaired-high", "unpaired-low", "reversed-pair"];

    /// <summary>Text every store refuses: <see cref="UnstorableText"/>, and text one UTF-8 byte
    /// over the default budget.</summary>
    public static TheoryData<string> RefusedText =>
        ["nul", "unpaired-high", "unpaired-low", "reversed-pair", "over-budget"];

    [Theory]
    [MemberData(nameof(RefusedText))]
    public async Task Input_OutsideTheTextRuleOrOverTheSizeBudget_IsRejectedAndLeavesTheKeyUnclaimed(
        string name
    )
    {
        string input = Refused(name);
        var key = Key();
        await using (var connection = await H.OpenAsync(Token))
        {
            await using var transaction = await H.BeginAsync(connection, Token);
            AssertRefused(
                name,
                "input",
                await Assert.ThrowsAsync<ArgumentException>(() =>
                    H.Receipts.AcquireAsync(transaction, key, input, Token)
                )
            );
            AssertRefused(
                name,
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
    public async Task Result_OutsideTheTextRule_IsRejectedOnConstruction(string name)
    {
        var key = Key();
        await using (var connection = await H.OpenAsync(Token))
        {
            await using var transaction = await H.BeginAsync(connection, Token);
            Assert.Null(await H.Receipts.AcquireAsync(transaction, key, "input", Token));
            await InsertEffectAsync(transaction);
            AssertRefused(
                name,
                "payload",
                Assert.Throws<ArgumentException>(() => new CommandReceiptContent(1, Refused(name)))
            );
            // The caller disposes the transaction instead of committing it.
        }

        await AssertCountsAsync(0);
        Assert.Null(await ExecuteAsync(key, "input", new(1, "executed")));
    }

    [Fact]
    public async Task InputAndResult_AtTheSizeBudget_AreKeptExactly()
    {
        string text = AtBudget();
        var key = Key();

        Assert.Null(await ExecuteAsync(key, text, new(1, text)));
        var replayed = await ExecuteAsync(key, text, new(1, "second"));
        Assert.Equal(text, replayed?.Payload);
        await AssertCountsAsync(1);
    }

    [Fact]
    public async Task ReceiptText_AtOrOverAStoresOwnBudget_IsKeptAtTheBudgetAndRefusedOverIt()
    {
        const int budget = 4096;
        var store = H.BudgetedReceipts(budget);
        string within = new('x', budget);
        var key = Key();
        await using (var connection = await H.OpenAsync(Token))
        {
            await using var transaction = await H.BeginAsync(connection, Token);
            Assert.Null(await store.AcquireAsync(transaction, key, within, Token));
            var result = await Assert.ThrowsAsync<ArgumentException>(() =>
                store.RetainAsync(transaction, key, within, new(1, new('x', 5 * 1024)), Token)
            );
            Assert.Equal("result", result.ParamName);
            // Two UTF-8 bytes in one UTF-16 code unit, so a length-based measure would admit it.
            string beyond = within[..^1] + "é";
            var input = await Assert.ThrowsAsync<ArgumentException>(() =>
                store.AcquireAsync(transaction, Key(), beyond, Token)
            );
            Assert.Equal("input", input.ParamName);

            await store.RetainAsync(transaction, key, within, new(1, within), Token);
            await transaction.CommitAsync(Token);
        }

        Assert.Equal(within, (await ExecuteAsync(key, within, new(1, "second")))?.Payload);
        Assert.Equal(1, await CountAsync(H.ReceiptTable));
    }

    /// <summary>A store with a larger budget than the default keeps longer text, and one with a
    /// smaller budget still replays it: only what a caller passes is measured.</summary>
    [Fact]
    public async Task RetainedResult_LongerThanTheReadingStoresBudget_IsReplayed()
    {
        string result = AtBudget() + "x";
        var key = Key();
        await using (var connection = await H.OpenAsync(Token))
        {
            await using var transaction = await H.BeginAsync(connection, Token);
            await H.BudgetedReceipts(2 * CommandReceiptStore.DefaultMaxTextBytes)
                .RetainAsync(transaction, key, "input", new(1, result), Token);
            await transaction.CommitAsync(Token);
        }

        await using var fresh = await H.OpenAsync(Token);
        await using var reading = await H.BeginAsync(fresh, Token);
        var replayed = await H.BudgetedReceipts(16).AcquireAsync(reading, key, "input", Token);
        Assert.Equal(result, replayed?.Payload);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void TextBudget_ZeroOrNegative_IsRejectedNamingItsParameter(int maxTextBytes) =>
        Assert.Equal(
            "maxTextBytes",
            Assert
                .Throws<ArgumentOutOfRangeException>(() => H.BudgetedReceipts(maxTextBytes))
                .ParamName
        );

    [Fact]
    public async Task Key_AfterItsReceiptIsDeleted_IsUnclaimedAgain()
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
    public async Task Key_AfterRollback_StaysUnclaimed(bool retained)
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
    public async Task Keys_DifferingOnlyInCaseOrUnicodeForm_KeepSeparateReceipts()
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

    // Three UTF-8 bytes in one UTF-16 code unit each: as many characters, which PostgreSQL's
    // varchar(n) counts, and as many UTF-8 bytes as an accepted scope and operation can have.
    [Fact]
    public async Task Key_OfMaximumLengthInThreeByteCharacters_IsRetainedAndReplayed()
    {
        var key = new CommandReceiptKey(
            new string('\u20ac', 256),
            new string('\u20ac', 128),
            Guid.NewGuid()
        );

        Assert.Null(await ExecuteAsync(key, "input", new(1, "first")));
        Assert.Equal(
            new CommandReceiptContent(1, "first"),
            await ExecuteAsync(key, "input", new(1, "replay"))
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

    [Fact]
    public async Task Transaction_AlreadyCommitted_IsRejectedOnAcquireAndRetain()
    {
        await using var connection = await H.OpenAsync(Token);
        var transaction = await H.BeginAsync(connection, Token);
        await transaction.CommitAsync(Token);

        // Npgsql refuses the completed transaction itself and the other providers reach the
        // library's check, so only the type is common to every database.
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

    /// <summary>The text a <see cref="RefusedText"/> case names. Theory data carries only the
    /// name, so the test data itself stays well-formed.</summary>
    protected static string Refused(string name) =>
        name switch
        {
            "nul" => "in\0put",
            "unpaired-high" => "input\uD800",
            "unpaired-low" => "\uDC00input",
            "reversed-pair" => "input\uDC00\uD800",
            _ => AtBudget() + "x",
        };

    /// <summary>Well-formed text of exactly <see cref="CommandReceiptStore.DefaultMaxTextBytes"/> UTF-8
    /// bytes in fewer UTF-16 code units: two-, three- and four-byte characters, padded with
    /// ASCII.</summary>
    protected static string AtBudget()
    {
        const string unit = "é€\uD83D\uDE00"; // 2 + 3 + 4 UTF-8 bytes
        int repeats = CommandReceiptStore.DefaultMaxTextBytes / 9;
        string text =
            string.Concat(Enumerable.Repeat(unit, repeats))
            + new string('a', CommandReceiptStore.DefaultMaxTextBytes - repeats * 9);
        Assert.Equal(CommandReceiptStore.DefaultMaxTextBytes, Encoding.UTF8.GetByteCount(text));
        return text;
    }

    /// <summary>Asserts the shared receipt text rule refused the named parameter for the named
    /// <see cref="RefusedText"/> case.</summary>
    protected static void AssertRefused(string name, string parameter, ArgumentException error)
    {
        Assert.Equal(parameter, error.ParamName);
        Assert.Equal(
            new ArgumentException(
                name == "over-budget"
                    ? "Receipt text must be at most 1048576 bytes in UTF-8."
                    : "Receipt text must be well-formed UTF-16 and contain no NUL.",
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
