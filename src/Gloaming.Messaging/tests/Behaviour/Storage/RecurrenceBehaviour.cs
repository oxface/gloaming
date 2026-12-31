using System.Data.Common;
using System.Text.Json;
using System.Transactions;
using Gloaming.Messaging.StorageAuthoring;

namespace Gloaming.Messaging.StorageBehaviour;

// The recurrence behaviours every storage path keeps: a generation's progress lasts or vanishes with
// its occurrences and the caller's transaction, and a refusal writes nothing. What each policy
// stages needs no database and is in RecurrencePlannerTests.
public abstract class RecurrenceBehaviour<TStore>
{
    private static readonly DateTimeOffset Anchor = new(2030, 3, 15, 9, 0, 0, TimeSpan.Zero);
    private static readonly RecurringIntentKey Key = new(
        "billing",
        Guid.Parse("00000000-0000-0000-0000-000000000051"),
        Guid.Parse("00000000-0000-0000-0000-000000000052")
    );

    private static readonly IntervalRecurrenceCalendar Hourly = new(
        "hourly-v1",
        Anchor,
        TimeSpan.FromHours(1)
    );
    private static readonly MissedOccurrences Missed = MissedOccurrences.CatchUp(10);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // A fresh database with the outbox, due-intent and generation tables.
    protected abstract Task<RecurrenceHarness<TStore>> HarnessAsync();

    // Planning compares the whole retained text with the one it writes today, so any change to it,
    // a property's name included, makes every generation registered before unplannable.
    [Fact]
    public async Task Registration_OfACatchUpGeneration_StoresThisDefinitionText()
    {
        await using var harness = await RegisteredAsync();
        string calendar = JsonSerializer.Serialize(Hourly.Descriptor);

        Assert.Equal(
            1L,
            await harness.CountAsync(
                harness.GenerationTable,
                $$"""definition = '{"Protocol":1,"Calendar":{{calendar}},"MissedPolicy":3,"CatchUpMax":10}'"""
            )
        );
    }

    // Planning writes the generation's progress with the occurrences, so the caller's commit alone
    // keeps both and the next plan continues from them.
    [Fact]
    public async Task Recurrence_PlannedAndCommittedTwice_StagesEachOccurrenceOnce()
    {
        await using var harness = await RegisteredAsync();

        Assert.Equal(new(3, 2, false), await PlanAsync(harness, Anchor.AddHours(2)));
        Assert.Equal(new(0, 0, false), await PlanAsync(harness, Anchor.AddHours(2)));
        Assert.Equal(3L, await IntentsAsync(harness, DueIntentState.Pending));
    }

    [Fact]
    public async Task Planning_BeforeACallerRollback_RollsBackWithTheCallerTransaction()
    {
        await using var harness = await RegisteredAsync();
        string registered = await GenerationAsync(harness);

        await harness.RolledBackAsync(async transaction =>
            Assert.Equal(
                new(3, 2, false),
                await PlanAsync(harness, transaction, Key, Anchor.AddHours(2))
            )
        );

        Assert.Equal(registered, await GenerationAsync(harness));
        Assert.Equal(0L, await harness.CountAsync(harness.DueIntentTable));
        Assert.Equal(new(3, 2, false), await PlanAsync(harness, Anchor.AddHours(2)));
    }

    [Fact]
    public async Task Stop_UndoneByASavepointRollback_LeavesTheGenerationAndItsOccurrenceActive()
    {
        await using var harness = await RegisteredAsync();
        await PlanAsync(harness, Anchor);

        await harness.CommitAsync(async transaction =>
        {
            await transaction.SaveAsync("before", Token);
            Assert.Equal(
                new(1, false),
                await harness.Recurrence.StopAsync(transaction, Key, 10, Token)
            );
            await transaction.RollbackAsync("before", Token);
        });

        Assert.Equal(new(1, false), await StopAsync(harness, 10));
    }

    [Fact]
    public async Task Stop_InBoundedCalls_SuppressesPendingOccurrencesAndEndsPlanning()
    {
        await using var harness = await RegisteredAsync();
        await PlanAsync(harness, Anchor.AddHours(1));

        Assert.Equal(new(1, true), await StopAsync(harness, 1));
        Assert.Equal(new(0, 0, false), await PlanAsync(harness, Anchor.AddDays(1)));
        Assert.Equal(new(1, false), await StopAsync(harness, 1));
        Assert.Equal(new(0, false), await StopAsync(harness, 1));
        Assert.Equal(1L, await GenerationsAsync(harness, RecurringIntentState.Stopped));
        Assert.Equal(2L, await IntentsAsync(harness, DueIntentState.Suppressed));
        Assert.Equal(2L, await harness.CountAsync(harness.DueIntentTable));
    }

    // Only the call that leaves no pending occurrence stops the generation. The time is the
    // database's at that call's write, not the start of the caller's transaction.
    [Fact]
    public async Task StoppedAt_OfAGenerationStoppedInBoundedCalls_IsTheTimeOfTheCallThatStoppedIt()
    {
        await using var harness = await RegisteredAsync();
        await PlanAsync(harness, Anchor.AddHours(1));
        Assert.Null(await harness.TimeAsync(harness.GenerationTable, "stopped_at"));

        Assert.Equal(new(1, true), await StopAsync(harness, 1));
        Assert.Null(await harness.TimeAsync(harness.GenerationTable, "stopped_at"));

        DateTimeOffset before = default;
        await harness.CommitAsync(async transaction =>
        {
            before = await harness.Storage.CutoffAfterCompletedWorkAsync();
            Assert.Equal(
                new(1, false),
                await harness.Recurrence.StopAsync(transaction, Key, 1, Token)
            );
        });
        var after = await harness.Storage.CutoffAfterCompletedWorkAsync();
        var stopped = await harness.TimeAsync(harness.GenerationTable, "stopped_at");
        Assert.NotNull(stopped);
        Assert.InRange(stopped.Value, before, after);

        Assert.Equal(new(0, false), await StopAsync(harness, 1));
        Assert.Equal(new(0, 0, false), await PlanAsync(harness, Anchor.AddDays(1)));
        Assert.Equal(stopped, await harness.TimeAsync(harness.GenerationTable, "stopped_at"));
    }

    [Fact]
    public async Task ReplacementGeneration_AfterAStop_HasNewIdentitiesWhileTheOldStagesNothing()
    {
        await using var harness = await RegisteredAsync();
        List<RecurringOccurrence> staged = [];
        await PlanAsync(harness, Anchor, staged: staged);
        await StopAsync(harness, 100);
        var replacement = new RecurringIntentKey(Key.ScopeKey, Key.ScheduleId, Guid.NewGuid());

        await RegisterAsync(harness, replacement);
        await PlanAsync(harness, Anchor, replacement, staged);
        Assert.Equal(new(0, 0, false), await PlanAsync(harness, Anchor));

        Assert.Equal(2, staged.Count);
        Assert.Single(staged.Select(occurrence => occurrence.DueAt).Distinct());
        Assert.Equal(2, staged.Select(occurrence => occurrence.MessageId).Distinct().Count());
        Assert.Equal(2, staged.Select(occurrence => occurrence.OccurrenceId).Distinct().Count());
        Assert.Equal(1L, await IntentsAsync(harness, DueIntentState.Suppressed));
        Assert.Equal(1L, await IntentsAsync(harness, DueIntentState.Pending));
    }

    [Fact]
    public async Task Planning_WithAnotherCalendarOrPolicy_IsRejectedAndChangesNothing()
    {
        await using var harness = await RegisteredAsync();
        string registered = await GenerationAsync(harness);
        var other = new IntervalRecurrenceCalendar("hourly-v2", Anchor, TimeSpan.FromHours(1));

        foreach (
            var (calendar, missed) in new[]
            {
                (other, Missed),
                (Hourly, MissedOccurrences.Skip),
                (Hourly, MissedOccurrences.CatchUp(11)),
            }
        )
            await harness.RolledBackAsync(transaction =>
                Assert.ThrowsAsync<InvalidOperationException>(() =>
                    harness.Recurrence.PlanAsync(
                        transaction,
                        Key,
                        calendar,
                        missed,
                        Anchor,
                        100,
                        new Envelopes(),
                        Token
                    )
                )
            );

        Assert.Equal(registered, await GenerationAsync(harness));
        Assert.Equal(0L, await harness.CountAsync(harness.DueIntentTable));
    }

    // Direct SQL can retain progress that planning cannot rebuild. Planning refuses it before any
    // change; stopping reads no progress, so it still ends the generation and its pending
    // occurrences.
    [Fact]
    public async Task Generation_WithUnreadableProgress_IsRejectedAsCorruptByPlanningButCanBeStopped()
    {
        await using var harness = await RegisteredAsync();
        await PlanAsync(harness, Anchor.AddHours(2));
        Assert.Equal(
            1,
            await harness.ExecuteAsync($"UPDATE {harness.GenerationTable} SET progress = 'null'")
        );

        await harness.CommitAsync(transaction =>
            Assert.ThrowsAsync<InvalidDataException>(() =>
                PlanAsync(harness, transaction, Key, Anchor.AddHours(4))
            )
        );

        Assert.Equal(3L, await IntentsAsync(harness, DueIntentState.Pending));
        Assert.Equal(1L, await GenerationsAsync(harness, RecurringIntentState.Active));
        Assert.Equal(new(3, false), await StopAsync(harness, 100));
        Assert.Equal(3L, await IntentsAsync(harness, DueIntentState.Suppressed));
        Assert.Equal(
            1L,
            await harness.CountAsync(
                harness.GenerationTable,
                $"progress = 'null' AND state = {(int)RecurringIntentState.Stopped}"
            )
        );
    }

    // The operations write JSON alone, so only direct SQL can try to store anything else, and the
    // table's check refuses it under its name. The same statement with the JSON value null
    // succeeds, so nothing but the text refused the first one.
    [Theory]
    [InlineData("definition")]
    [InlineData("progress")]
    public async Task Generation_ChangedToTextThatIsNotJson_IsRefusedByTheTable(string column)
    {
        await using var harness = await RegisteredAsync();
        string registered = await GenerationAsync(harness);

        var refusal = await Assert.ThrowsAnyAsync<DbException>(() => ChangeAsync("hourly"));

        Assert.Contains(harness.JsonCheck, refusal.Message, StringComparison.Ordinal);
        Assert.Equal(registered, await GenerationAsync(harness));
        Assert.Equal(1, await ChangeAsync("null"));

        Task<int> ChangeAsync(string text) =>
            harness.ExecuteAsync($"UPDATE {harness.GenerationTable} SET {column} = '{text}'");
    }

    // The definition holds the descriptor as a JSON string, where U+0000 is an escape. The table's
    // check admits that escape, which PostgreSQL's jsonb does not.
    [Fact]
    public async Task Generation_OfACalendarWithANulInItsDescriptor_IsStoredAndPlanned()
    {
        await using var harness = await HarnessAsync();
        var calendar = new DescribedCalendar("hourly\0v1");

        await harness.CommitAsync(transaction =>
            harness.Recurrence.RegisterAsync(transaction, Key, calendar, Missed, Token)
        );
        var plan = await harness.CommitAsync(transaction =>
            harness.Recurrence.PlanAsync(
                transaction,
                Key,
                calendar,
                Missed,
                Anchor.AddHours(2),
                100,
                new Envelopes(),
                Token
            )
        );

        Assert.Equal(new(3, 2, false), plan);
    }

    [Fact]
    public async Task RecurrenceOperations_BesideAnAmbientTransaction_AreRejected()
    {
        await using var harness = await RegisteredAsync();
        await using var transaction = await harness.Storage.BeginAsync();
        using var ambient = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled);
        var recurrence = harness.Recurrence;
        foreach (
            var call in new Func<Task>[]
            {
                () => recurrence.RegisterAsync(transaction.Transaction, Key, Hourly, Missed, Token),
                () => PlanAsync(harness, transaction.Transaction, Key, Anchor),
                () => recurrence.StopAsync(transaction.Transaction, Key, 1, Token),
            }
        )
            await Assert.ThrowsAsync<InvalidOperationException>(call);
    }

    // A fresh database with one registered generation.
    private async Task<RecurrenceHarness<TStore>> RegisteredAsync()
    {
        var harness = await HarnessAsync();
        await RegisterAsync(harness, Key);
        return harness;
    }

    private static Task RegisterAsync(RecurrenceHarness<TStore> harness, RecurringIntentKey key) =>
        harness.CommitAsync(transaction =>
            harness.Recurrence.RegisterAsync(transaction, key, Hourly, Missed, Token)
        );

    private static Task<RecurrencePlan> PlanAsync(
        RecurrenceHarness<TStore> harness,
        DateTimeOffset observedAt,
        RecurringIntentKey? key = null,
        List<RecurringOccurrence>? staged = null
    ) =>
        harness.CommitAsync(transaction =>
            PlanAsync(harness, transaction, key ?? Key, observedAt, staged: staged)
        );

    private static Task<RecurrencePlan> PlanAsync(
        RecurrenceHarness<TStore> harness,
        DbTransaction transaction,
        RecurringIntentKey key,
        DateTimeOffset observedAt,
        int maxExamined = 100,
        List<RecurringOccurrence>? staged = null
    ) =>
        harness.Recurrence.PlanAsync(
            transaction,
            key,
            Hourly,
            Missed,
            observedAt,
            maxExamined,
            new Envelopes(staged),
            Token
        );

    private static Task<RecurrenceStop> StopAsync(
        RecurrenceHarness<TStore> harness,
        int maxCount
    ) =>
        harness.CommitAsync(transaction =>
            harness.Recurrence.StopAsync(transaction, Key, maxCount, Token)
        );

    private sealed class Envelopes(List<RecurringOccurrence>? staged = null)
        : IRecurrenceEnvelopeFactory
    {
        public OutgoingMessage Create(RecurringOccurrence occurrence)
        {
            staged?.Add(occurrence);
            return new(
                occurrence.MessageId,
                "billing.route",
                "billing.hourly",
                1,
                JsonElement.Parse("{}")
            );
        }
    }

    private static Task<long> IntentsAsync(
        RecurrenceHarness<TStore> harness,
        DueIntentState state
    ) => harness.CountAsync(harness.DueIntentTable, $"state = {(int)state}");

    private static Task<long> GenerationsAsync(
        RecurrenceHarness<TStore> harness,
        RecurringIntentState state
    ) => harness.CountAsync(harness.GenerationTable, $"state = {(int)state}");

    // Everything the single generation stores beside its key.
    private static async Task<string> GenerationAsync(RecurrenceHarness<TStore> harness)
    {
        await using var command = harness.Storage.Reads.CreateCommand();
        command.CommandText = $"SELECT definition, progress, state FROM {harness.GenerationTable}";
        await using var reader = await command.ExecuteReaderAsync(Token);
        Assert.True(await reader.ReadAsync(Token));
        return $"{reader.GetString(0)} {reader.GetString(1)} {reader.GetInt32(2)}";
    }

    // A consumer's own calendar: the hourly one under another description.
    private sealed class DescribedCalendar(string descriptor) : IRecurrenceCalendar
    {
        public string Descriptor => descriptor;

        public DateTimeOffset? NextAfter(DateTimeOffset after) => Hourly.NextAfter(after);
    }
}
