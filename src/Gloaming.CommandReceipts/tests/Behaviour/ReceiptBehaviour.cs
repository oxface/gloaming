using System.Text;

namespace Gloaming.CommandReceipts.Behaviour;

/// <summary>The receipt behaviour every database store must show to one attempt at a time. What
/// several attempts on one key see is <see cref="ReceiptContentionBehaviour"/>.</summary>
public abstract partial class ReceiptBehaviour(ReceiptHarness harness) : ReceiptProof(harness)
{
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
        var conflict = await Assert.ThrowsAsync<CommandReceiptConflictException>(() =>
            ExecuteAsync(key, text + "x", new(1, "changed"))
        );
        Assert.Equal(key, conflict.Key);
        await AssertCountsAsync(1);
    }

    /// <summary>The time is the database's at the insert, not the start of the caller's
    /// transaction, and a replay keeps it.</summary>
    [Fact]
    public async Task RetainedAt_OfAReceiptThatIsThenReplayed_IsTheTimeOfItsRetention()
    {
        var key = Key();
        await using var connection = await H.OpenAsync(Token);
        await using var command = connection.CreateCommand();
        await using (var transaction = await H.BeginAsync(connection, Token))
        {
            Assert.Null(await H.Receipts.AcquireAsync(transaction, key, "input", Token));
            command.Transaction = transaction;
            command.CommandText = $"SELECT {H.ClockSql}";
            var before = command.CreateParameter();
            before.ParameterName = "before";
            before.Value = await command.ExecuteScalarAsync(Token);
            command.Parameters.Add(before);
            await H.Receipts.RetainAsync(transaction, key, "input", new(1, "result"), Token);
            await transaction.CommitAsync(Token);
        }

        command.Transaction = null;
        command.CommandText =
            $"SELECT retained_at FROM {H.ReceiptTable} WHERE retained_at BETWEEN @before AND {H.ClockSql}";
        object? retainedAt = await command.ExecuteScalarAsync(Token);
        Assert.NotNull(retainedAt);

        Assert.NotNull(await ExecuteAsync(key, "input", new(1, "second")));
        Assert.Equal(retainedAt, await command.ExecuteScalarAsync(Token));
    }

    /// <summary>Text every store refuses: text no store keeps exactly, since PostgreSQL text can't
    /// hold NUL, Npgsql refuses an unpaired surrogate, and SqlClient and Microsoft.Data.Sqlite
    /// replace it with U+FFFD; and text one UTF-8 byte over the default budget.</summary>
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
            await Assert.ThrowsAsync<ArgumentException>("input", () =>
                H.Receipts.AcquireAsync(transaction, key, input, Token)
            );
            await Assert.ThrowsAsync<ArgumentException>("input", () =>
                H.Receipts.RetainAsync(transaction, key, input, new(1, "result"), Token)
            );
            await transaction.CommitAsync(Token);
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

    [Fact]
    public async Task StoredReceipt_ThatCanNoLongerBeRead_ThrowsInvalidDataWithoutTheStoredText()
    {
        var key = Key();
        Assert.Null(await ExecuteAsync(key, "input", new(1, "private result")));

        await using (var connection = await H.OpenAsync(Token))
        {
            await using var damage = connection.CreateCommand();
            damage.CommandText = H.UnreadableReceiptSql;
            await damage.ExecuteNonQueryAsync(Token);
        }

        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            ExecuteAsync(key, "input", new(1, "again"))
        );
        Assert.IsAssignableFrom<ArgumentException>(error.InnerException);
        Assert.DoesNotContain("private", error.ToString(), StringComparison.Ordinal);
        await AssertCountsAsync(1);
    }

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
}
