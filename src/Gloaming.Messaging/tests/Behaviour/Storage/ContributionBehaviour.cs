using System.Data.Common;
using System.Text.Json;
using System.Transactions;
using Gloaming.Messaging.StorageAuthoring;

namespace Gloaming.Messaging.StorageBehaviour;

// Contribution sets: the last required contribution or the timeout closes a set with one notice.
public abstract class ContributionBehaviour<TStore> : SchedulingSuite<TStore>
{
    [Fact]
    public async Task LastRequiredContribution_OnArrival_EnqueuesOneNoticeAndSuppressesTheTimeoutSignal()
    {
        await using var harness = await HarnessAsync();
        var key = Set();
        var definition = Definition();
        await RegisterAsync(harness, key, definition);

        Assert.Equal(ContributionResult.Accepted, await AddAsync(harness, key, "cyd"));
        Assert.Equal(ContributionResult.Duplicate, await AddAsync(harness, key, "cyd"));
        Assert.Equal(0L, await OutboxAsync(harness));
        Assert.Equal(ContributionResult.Completed, await AddAsync(harness, key, "ana"));

        Assert.Equal(ContributionResult.AlreadyCompleted, await AddAsync(harness, key, "ben"));
        Assert.Equal(ContributionResult.Duplicate, await AddAsync(harness, key, "ana"));
        Assert.Equal(
            ContributionTimeoutResult.AlreadyCompleted,
            await TimeoutAsync(harness, key, Due)
        );
        Assert.Equal(2L, await harness.CountAsync(harness.ContributionTable));
        Assert.Equal(1L, await IntentsAsync(harness, DueIntentState.Suppressed));
        Assert.Empty(await ReleaseAsync(harness, Due));
        AssertSameEnvelope(definition.Completion, Assert.Single(await DispatchAsync(harness)));
    }

    [Fact]
    public async Task Timeout_FromItsDueInstant_ClosesTheSetWithOnlyTheTimeoutNotice()
    {
        await using var harness = await HarnessAsync();
        var key = Set();
        var definition = Definition();
        await RegisterAsync(harness, key, definition);
        Assert.Equal(ContributionResult.Accepted, await AddAsync(harness, key, "ana"));

        Assert.Equal(
            ContributionTimeoutResult.NotDue,
            await TimeoutAsync(harness, key, Due.AddMicroseconds(-1))
        );
        Assert.Equal(ContributionTimeoutResult.TimedOut, await TimeoutAsync(harness, key, Due));
        Assert.Equal(
            ContributionTimeoutResult.AlreadyTimedOut,
            await TimeoutAsync(harness, key, Due)
        );
        Assert.Equal(ContributionResult.AlreadyTimedOut, await AddAsync(harness, key, "ben"));
        Assert.Equal(ContributionResult.Duplicate, await AddAsync(harness, key, "ana"));

        Assert.Equal(1L, await harness.CountAsync(harness.ContributionTable));
        Assert.Equal(1L, await IntentsAsync(harness, DueIntentState.Suppressed));
        AssertSameEnvelope(
            definition.Timeout!.Outcome,
            Assert.Single(await DispatchAsync(harness))
        );
    }

    // The time is the database's at the closing write, not the start of the caller's transaction and
    // not the instant that the caller observed.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ClosedAt_OfASetThatCompletesOrTimesOut_IsTheTimeOfTheClosingCall(
        bool completes
    )
    {
        await using var harness = await HarnessAsync();
        var key = Set();
        await RegisterAsync(harness, key, Definition());
        Assert.Equal(ContributionResult.Accepted, await AddAsync(harness, key, "ana"));
        Assert.Null(await harness.TimeAsync(harness.SetTable, "closed_at"));

        DateTimeOffset before = default;
        await harness.CommitAsync(async transaction =>
        {
            before = await harness.Storage.CutoffAfterCompletedWorkAsync();
            var sets = harness.ContributionSets();
            if (completes)
                Assert.Equal(
                    ContributionResult.Completed,
                    await sets.AddAsync(transaction, key, "ben", Value(), Token)
                );
            else
                Assert.Equal(
                    ContributionTimeoutResult.TimedOut,
                    await sets.TimeoutAsync(transaction, key, Due, Token)
                );
        });
        var after = await harness.Storage.CutoffAfterCompletedWorkAsync();
        var closed = await harness.TimeAsync(harness.SetTable, "closed_at");
        Assert.NotNull(closed);
        Assert.InRange(closed.Value, before, after);

        await AddAsync(harness, key, "cyd");
        await TimeoutAsync(harness, key, Due);
        Assert.Equal(closed, await harness.TimeAsync(harness.SetTable, "closed_at"));
    }

    // The signal only prompts its receiver: a set can still complete after the signal is released,
    // and the released signal stays.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TimeoutSignal_AlreadyReleased_ClosesNothingAndIsNotRecalled(bool completes)
    {
        await using var harness = await HarnessAsync();
        var key = Set();
        var definition = Definition();
        await RegisterAsync(harness, key, definition);
        await AddAsync(harness, key, "ana");
        Assert.Equal([definition.Timeout!.Signal.MessageId], await ReleaseAsync(harness, Due));

        if (completes)
            Assert.Equal(ContributionResult.Completed, await AddAsync(harness, key, "ben"));
        Assert.Equal(
            completes
                ? ContributionTimeoutResult.AlreadyCompleted
                : ContributionTimeoutResult.TimedOut,
            await TimeoutAsync(harness, key, Due)
        );

        Assert.Equal(1L, await IntentsAsync(harness, DueIntentState.Released));
        Assert.Collection(
            await DispatchAsync(harness),
            signal => AssertSameEnvelope(definition.Timeout.Signal, signal),
            notice =>
                AssertSameEnvelope(
                    completes ? definition.Completion : definition.Timeout.Outcome,
                    notice
                )
        );
    }

    [Fact]
    public async Task RepeatedContribution_RespelledOrChanged_IsADuplicateOnlyForEqualContent()
    {
        await using var harness = await HarnessAsync();
        var key = Set();
        await RegisterAsync(harness, key, Definition());
        await AddAsync(harness, key, "ana", Value("""{"a":1.50,"b":[true,"é"]}"""));

        Assert.Equal(
            ContributionResult.Duplicate,
            await AddAsync(harness, key, "ana", Value("""{ "b": [true, "\u00e9"], "a": 1.5 }"""))
        );
        foreach (
            var different in new[]
            {
                Value("""{"a":1.51,"b":[true,"é"]}"""),
                new ContributionValue("billing.other", 1, Json("""{"a":1.50,"b":[true,"é"]}""")),
                new ContributionValue("billing.answer", 2, Json("""{"a":1.50,"b":[true,"é"]}""")),
            }
        )
            await RefusedAsync<ContributionConflictException>(harness, transaction =>
                harness.ContributionSets().AddAsync(transaction, key, "ana", different, Token)
            );

        Assert.Equal(1L, await harness.CountAsync(harness.ContributionTable));
        Assert.Equal(ContributionResult.Completed, await AddAsync(harness, key, "ben"));
    }

    [Fact]
    public async Task ContributionOperation_NamingAnUnknownContributorSetOrTimeout_IsRejectedAndLeavesTheSetOpen()
    {
        await using var harness = await HarnessAsync();
        var key = Set();
        var sets = harness.ContributionSets();
        await RegisterAsync(harness, key, new(["ana"], 1, Message(), null));

        Assert.Equal(
            "contributorId",
            (
                await RefusedAsync<ArgumentException>(harness, transaction =>
                    sets.AddAsync(transaction, key, "Ana", Value(), Token)
                )
            ).ParamName
        );
        await RefusedAsync<InvalidOperationException>(harness, transaction =>
            sets.AddAsync(transaction, Set(), "ana", Value(), Token)
        );
        await RefusedAsync<InvalidOperationException>(harness, transaction =>
            sets.TimeoutAsync(transaction, key, Due, Token)
        );
        Assert.Equal(0L, await harness.CountAsync(harness.ContributionTable));
        Assert.Equal(1L, await harness.CountAsync(harness.SetTable, "state = 1"));
        Assert.Equal(0L, await harness.CountAsync(harness.DueIntentTable));
        Assert.Equal(ContributionResult.Completed, await AddAsync(harness, key, "ana"));
    }

    [Fact]
    public async Task RegistrationContributionAndTimeout_BeforeACallerRollback_RollBackWithTheCallerTransaction()
    {
        await using var harness = await HarnessAsync();
        var key = Set();
        var definition = Definition();
        var sets = harness.ContributionSets();

        await harness.RolledBackAsync(transaction =>
            sets.RegisterAsync(transaction, key, definition, Token)
        );
        Assert.Equal(0L, await harness.CountAsync(harness.SetTable));
        Assert.Equal(0L, await harness.CountAsync(harness.DueIntentTable));

        await RegisterAsync(harness, key, definition);
        await AddAsync(harness, key, "ana");
        await harness.RolledBackAsync(async transaction =>
            Assert.Equal(
                ContributionResult.Completed,
                await sets.AddAsync(transaction, key, "ben", Value(), Token)
            )
        );
        await harness.RolledBackAsync(async transaction =>
            Assert.Equal(
                ContributionTimeoutResult.TimedOut,
                await sets.TimeoutAsync(transaction, key, Due, Token)
            )
        );

        Assert.Equal(0L, await OutboxAsync(harness));
        Assert.Equal(1L, await IntentsAsync(harness, DueIntentState.Pending));
        Assert.Equal(1L, await harness.CountAsync(harness.ContributionTable));
        Assert.Equal(ContributionResult.Completed, await AddAsync(harness, key, "ben"));
    }

    [Fact]
    public async Task ContributionSet_RegisteredWithAUsedKey_FailsAtTheDatabaseAndKeepsTheFirst()
    {
        await using var harness = await HarnessAsync();
        var key = Set();
        await RegisterAsync(harness, key, new(["ana"], 1, Message(), null));
        await using (var transaction = await harness.Storage.BeginAsync())
        {
            await Assert.ThrowsAnyAsync<DbException>(() =>
                harness
                    .ContributionSets()
                    .RegisterAsync(
                        transaction.Transaction,
                        key,
                        new(["ben"], 1, Message(), null),
                        Token
                    )
            );
            await transaction.RollbackAsync();
        }

        Assert.Equal(ContributionResult.Completed, await AddAsync(harness, key, "ana"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RetainedNotice_OnCompletionOrTimeout_IsEnqueuedWithItsCompleteEnvelope(
        bool completes
    )
    {
        await using var harness = await HarnessAsync();
        var key = Set();
        var notice = Complete();
        await RegisterAsync(
            harness,
            key,
            new(
                ["ana"],
                1,
                completes ? notice : Message(),
                new(Due, Message(), completes ? Message() : notice)
            )
        );
        if (completes)
            await AddAsync(harness, key, "ana");
        else
            await TimeoutAsync(harness, key, Due);

        AssertSameEnvelope(notice, Assert.Single(await DispatchAsync(harness)));
    }

    // Contributions and all three notices are bounded where they enter the database. The outbox
    // applies its own budget to a notice, before the closing operation writes anything.
    [Fact]
    public async Task ContributionOrNoticePayload_BeyondABudget_IsRejectedBeforeAnyWrite()
    {
        const int budget = 128;
        await using var harness = await HarnessAsync();
        var sets = harness.ContributionSets(harness.Storage.Outbox, budget);
        var small = Notice(budget);
        var large = Notice(budget + 1);
        foreach (
            var definition in new[]
            {
                new ContributionSetDefinition(["ana"], 1, large, null),
                new ContributionSetDefinition(["ana"], 1, small, new(Due, large, Message())),
                new ContributionSetDefinition(["ana"], 1, small, new(Due, Message(), large)),
            }
        )
            await RefusedAsync<JsonException>(harness, transaction =>
                sets.RegisterAsync(transaction, Set(), definition, Token)
            );
        Assert.Equal(0L, await harness.CountAsync(harness.SetTable));
        Assert.Equal(0L, await harness.CountAsync(harness.DueIntentTable));

        var key = Set();
        await harness.CommitAsync(transaction =>
            sets.RegisterAsync(
                transaction,
                key,
                new(["ana"], 1, small, new(Due, Message(), Notice(budget))),
                Token
            )
        );
        await RefusedAsync<JsonException>(harness, transaction =>
            sets.AddAsync(transaction, key, "ana", new("answer", 1, Sized(budget + 1)), Token)
        );

        var strict = harness.ContributionSets(harness.Storage.BudgetedOutbox(budget - 1));
        await RefusedAsync<JsonException>(harness, transaction =>
            strict.AddAsync(transaction, key, "ana", Value(), Token)
        );
        await RefusedAsync<JsonException>(harness, transaction =>
            strict.TimeoutAsync(transaction, key, Due, Token)
        );
        Assert.Equal(0L, await harness.CountAsync(harness.ContributionTable));
        Assert.Equal(1L, await IntentsAsync(harness, DueIntentState.Pending));
        Assert.Equal(1L, await harness.CountAsync(harness.SetTable, "state = 1"));

        // A notice at the outbox's budget still fits after the database re-rendered it.
        Assert.Equal(
            ContributionResult.Completed,
            await harness.CommitAsync(transaction =>
                harness
                    .ContributionSets(harness.Storage.BudgetedOutbox(budget))
                    .AddAsync(transaction, key, "ana", new("answer", 1, Sized(budget)), Token)
            )
        );

        // Many short members, so whitespace a database adds would exceed the budget.
        static OutgoingMessage Notice(int bytes)
        {
            string members = string.Join(',', Enumerable.Repeat("1", (bytes - 2) / 2));
            string text = $"[{members}]";
            return new(
                Guid.NewGuid(),
                "billing.route",
                "billing.notice",
                1,
                Json(text.Replace("[1", "[" + new string('1', bytes - text.Length + 1)))
            );
        }
    }

    // Values only another writer could leave fail closed: nothing is written, and the caller's
    // transaction still works.
    [Theory]
    [InlineData("expected = 'null'")]
    [InlineData("expected = '{\"Protocol\":\"one\"}'")]
    [InlineData("expected = '{\"Protocol\":2,\"Identities\":[\"ana\"],\"Required\":1}'")]
    [InlineData("completion = '{\"Protocol\":1}'")]
    [InlineData("completion = '{\"Protocol\":1,\"Message\":{}}'")]
    public async Task ContributionSet_WithAnUnreadableStoredDefinition_IsRejectedAsCorruptAndUnchanged(
        string assignment
    )
    {
        await using var harness = await HarnessAsync();
        var key = Set();
        await RegisterAsync(harness, key, Definition());
        await AddAsync(harness, key, "ana");
        await AddAsync(harness, key, "ben");
        Assert.Equal(1, await harness.ExecuteAsync($"UPDATE {harness.SetTable} SET {assignment}"));

        var sets = harness.ContributionSets();
        await RefusedAsync<InvalidDataException>(harness, transaction =>
            sets.AddAsync(transaction, key, "cyd", Value(), Token)
        );
        await RefusedAsync<InvalidDataException>(harness, transaction =>
            sets.TimeoutAsync(transaction, key, Due, Token)
        );

        Assert.Equal(2L, await harness.CountAsync(harness.ContributionTable));
        Assert.Equal(1L, await OutboxAsync(harness));
        Assert.Equal(1L, await harness.CountAsync(harness.SetTable, "state = 2"));
    }

    // Adding reads the contributor's own stored value and counts the others, so only the
    // contributor whose value is unreadable is refused. The last value nests deeper than the JSON
    // reader accepts.
    [Theory]
    [InlineData("name = ''")]
    [InlineData("payload = 'null'")]
    [InlineData(
        "payload = '[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]'"
    )]
    public async Task RepeatedContribution_WithAnUnreadableStoredValue_IsRejectedAsCorruptForItsContributorOnly(
        string assignment
    )
    {
        await using var harness = await HarnessAsync();
        var key = Set();
        await RegisterAsync(harness, key, Definition());
        await AddAsync(harness, key, "ana");
        Assert.Equal(
            1,
            await harness.ExecuteAsync($"UPDATE {harness.ContributionTable} SET {assignment}")
        );

        await RefusedAsync<InvalidDataException>(harness, transaction =>
            harness.ContributionSets().AddAsync(transaction, key, "ana", Value(), Token)
        );
        Assert.Equal(1L, await harness.CountAsync(harness.ContributionTable));
        Assert.Equal(1L, await harness.CountAsync(harness.SetTable, "state = 1"));

        Assert.Equal(ContributionResult.Completed, await AddAsync(harness, key, "ben"));
    }

    [Fact]
    public async Task ContributionSet_OfOneHundredFiftyInAStoreAcceptingTwoHundred_IsRegistered()
    {
        await using var harness = await HarnessAsync();
        var key = Set();
        await harness.CommitAsync(transaction =>
            harness
                .ContributionSets(harness.Storage.Outbox, maxExpected: 200)
                .RegisterAsync(transaction, key, Expecting(150), Token)
        );

        Assert.Equal(ContributionResult.Accepted, await AddAsync(harness, key, "contributor-150"));
    }

    private static ContributionSetDefinition Expecting(int contributors) =>
        new(
            Enumerable.Range(1, contributors).Select(number => $"contributor-{number}"),
            2,
            Message(),
            new(Due, Message(), Message())
        );

    // Timing out reads no contributions, so an unreadable one cannot keep a set open.
    [Fact]
    public async Task Timeout_WithAnUnreadableContribution_StillClosesTheSet()
    {
        await using var harness = await HarnessAsync();
        var key = Set();
        await RegisterAsync(harness, key, Definition());
        await AddAsync(harness, key, "ana");
        Assert.Equal(
            1,
            await harness.ExecuteAsync($"UPDATE {harness.ContributionTable} SET payload = 'null'")
        );

        Assert.Equal(ContributionTimeoutResult.TimedOut, await TimeoutAsync(harness, key, Due));
        Assert.Equal(1L, await OutboxAsync(harness));
    }

    // A signal row can be gone, so there is nothing to suppress and the set still closes.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ContributionSet_WithAMissingTimeoutSignal_ClosesWithOneNotice(bool completes)
    {
        await using var harness = await HarnessAsync();
        var key = Set();
        var definition = Definition();
        await RegisterAsync(harness, key, definition);
        await AddAsync(harness, key, "ana");
        Assert.Equal(
            1,
            await harness.ExecuteAsync($"DELETE FROM {harness.DueIntentTable} WHERE state = 1")
        );

        if (completes)
            Assert.Equal(ContributionResult.Completed, await AddAsync(harness, key, "ben"));
        else
            Assert.Equal(ContributionTimeoutResult.TimedOut, await TimeoutAsync(harness, key, Due));

        Assert.Equal(
            completes
                ? ContributionTimeoutResult.AlreadyCompleted
                : ContributionTimeoutResult.AlreadyTimedOut,
            await TimeoutAsync(harness, key, Due)
        );
        AssertSameEnvelope(
            completes ? definition.Completion : definition.Timeout!.Outcome,
            Assert.Single(await DispatchAsync(harness))
        );
    }

    [Fact]
    public async Task ContributionConflict_InOneOfTwoSets_NamesTheSetAndTheContributor()
    {
        await using var harness = await HarnessAsync();
        var key = Set();
        await RegisterAsync(harness, Set(), Definition());
        await RegisterAsync(harness, key, Definition());
        await AddAsync(harness, key, "ana", Value("""{"a":1}"""));

        var conflict = await RefusedAsync<ContributionConflictException>(harness, transaction =>
            harness
                .ContributionSets()
                .AddAsync(transaction, key, "ana", Value("""{"a":2}"""), Token)
        );

        Assert.Equal((key, "ana"), (conflict.Key, conflict.ContributorId));
    }

    // No call here reaches the outbox or the due intents: the set stays open, and the new one has no
    // timeout signal to stage. So only the call's own check can refuse it.
    [Fact]
    public async Task ContributionOperations_BesideAnAmbientTransaction_AreRejected()
    {
        await using var harness = await HarnessAsync();
        var set = Set();
        await RegisterAsync(harness, set, Definition());
        var sets = harness.ContributionSets();
        await using var transaction = await harness.Storage.BeginAsync();
        using var ambient = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled);
        foreach (
            var call in new Func<DbTransaction, Task>[]
            {
                tx => sets.RegisterAsync(tx, Set(), new(["ana"], 1, Message(), null), Token),
                tx => sets.AddAsync(tx, set, "ana", Value(), Token),
                tx => sets.TimeoutAsync(tx, set, Due.AddMinutes(-1), Token),
            }
        )
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                call(transaction.Transaction)
            );
    }
}
