using System.Data.Common;
using Gloaming.Messaging.RecurrenceProof;
using Gloaming.Messaging.TestSupport;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;

namespace Gloaming.Messaging.RecurrencePostgres.IntegrationTests;

// Progress and occurrences last or vanish together with the caller's transaction, and competing
// operations decide on what the earlier one committed.
public sealed class RecurrenceTransactionTests(PostgreSqlFixture postgres)
    : RecurrenceProof(postgres)
{
    [Fact]
    public async Task Planning_BeforeACallerRollback_RollsBackWithTheCallerTransaction()
    {
        var definition = Interval(MissedOccurrences.CatchUp(2));
        string connection = await SetupAsync(definition);
        string progress;
        await using (var read = RecurrenceDatabase.Open(connection))
            progress = (await read.Set<RecurringIntentRow>().SingleAsync(Token)).Progress;

        await using (var database = RecurrenceDatabase.Open(connection))
        {
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            await RecurrenceDatabase.Recurrence.PlanAsync(
                database.Transaction,
                Key,
                definition.Calendar,
                definition.Missed,
                Anchor.AddMinutes(10),
                100,
                Maintenance,
                Token
            );

            await transaction.RollbackAsync(Token);
        }

        await ExpectedAsync(connection);
        await using (var read = RecurrenceDatabase.Open(connection))
            Assert.Equal(
                progress,
                (await read.Set<RecurringIntentRow>().SingleAsync(Token)).Progress
            );

        await PlanAsync(connection, definition, Anchor.AddMinutes(10));
        await ExpectedAsync(connection, Anchor.AddMinutes(5), Anchor.AddMinutes(10));
    }

    [Fact]
    public async Task Stop_UndoneByASavepointRollback_LeavesTheGenerationAndItsOccurrenceActive()
    {
        var definition = Interval(MissedOccurrences.Skip);
        string connection = await SetupAsync(definition);
        await PlanAsync(connection, definition, Anchor);
        await using (var database = RecurrenceDatabase.Open(connection))
        {
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            await transaction.CreateSavepointAsync("before", Token);
            Assert.Equal(
                new(1, false),
                await RecurrenceDatabase.Recurrence.StopAsync(database.Transaction, Key, 10, Token)
            );
            await transaction.RollbackToSavepointAsync("before", Token);
            await transaction.CommitAsync(Token);
        }

        Assert.Equal(new(1, false), await StopAsync(connection, 10));
    }

    [Fact]
    public async Task Planning_BeforeAFailedBusinessSave_RollsBackAndLaterStagesTheSameMessageId()
    {
        var definition = Interval(MissedOccurrences.Skip);
        string connection = await SetupAsync(definition);
        Guid proposed;
        await using (var database = RecurrenceDatabase.Open(connection))
        {
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            await RecurrenceDatabase.Recurrence.PlanAsync(
                database.Transaction,
                Key,
                definition.Calendar,
                definition.Missed,
                Anchor,
                10,
                Maintenance,
                Token
            );
            proposed = (await database.Set<DueIntentRow>().SingleAsync(Token)).MessageId;
            database.Add(new MaintenanceProbe { Id = 1 });
            var failure = await Assert.ThrowsAsync<DbUpdateException>(() =>
                database.SaveChangesAsync(Token)
            );
            Assert.Equal(
                PostgresErrorCodes.NotNullViolation,
                Assert.IsType<PostgresException>(failure.InnerException).SqlState
            );
            await transaction.RollbackAsync(Token);
        }

        await ExpectedAsync(connection);
        await PlanAsync(connection, definition, Anchor);
        await using var read = RecurrenceDatabase.Open(connection);
        Assert.Equal(proposed, (await read.Set<DueIntentRow>().SingleAsync(Token)).MessageId);
        Assert.Equal(0, await read.Set<MaintenanceProbe>().CountAsync(Token));
    }

    [Fact]
    public async Task Planning_AfterALostCommitResponse_StagesNoOccurrenceTwice()
    {
        var definition = Interval(MissedOccurrences.CatchUp(2));
        string connection = await SetupAsync(definition);
        Guid[] proposed;
        await using (var database = RecurrenceDatabase.Open(connection, new LoseResponse()))
        {
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            await RecurrenceDatabase.Recurrence.PlanAsync(
                database.Transaction,
                Key,
                definition.Calendar,
                definition.Missed,
                Anchor.AddMinutes(10),
                100,
                Maintenance,
                Token
            );
            proposed = await database
                .Set<DueIntentRow>()
                .Select(row => row.MessageId)
                .Order()
                .ToArrayAsync(Token);
            await Assert.ThrowsAsync<IOException>(() => transaction.CommitAsync(Token));
        }

        // Fresh observation advances from committed progress rather than re-enqueuing either retained occurrence.
        await PlanAsync(connection, definition, Anchor.AddMinutes(10));
        await using var read = RecurrenceDatabase.Open(connection);
        Assert.Equal(3, await read.Set<DueIntentRow>().CountAsync(Token));
        Assert.Equal(
            proposed,
            await read.Set<DueIntentRow>()
                .Where(row => row.DueAt <= Anchor.AddMinutes(10))
                .Select(row => row.MessageId)
                .Order()
                .ToArrayAsync(Token)
        );
        await ExpectedAsync(
            connection,
            Anchor.AddMinutes(5),
            Anchor.AddMinutes(10),
            Anchor.AddMinutes(15)
        );
    }

    [Fact]
    public async Task CompetingPlanners_OfOneGeneration_WaitAndStageTheOccurrenceOnce()
    {
        var definition = Interval(MissedOccurrences.Skip);
        string connection = await SetupAsync(definition);
        await using var first = RecurrenceDatabase.Open(connection);
        await using var transaction = await first.Database.BeginTransactionAsync(Token);
        var firstPlan = await RecurrenceDatabase.Recurrence.PlanAsync(
            first.Transaction,
            Key,
            definition.Calendar,
            definition.Missed,
            Anchor,
            10,
            Maintenance,
            Token
        );
        var second = PlanAsync(connection, definition, Anchor);
        await WaitForLockAsync(connection);
        Assert.False(second.IsCompleted);
        await transaction.CommitAsync(Token);
        Assert.Equal(1, firstPlan.Staged);
        Assert.Equal(0, (await second).Staged);
        await ExpectedAsync(connection, Anchor.AddMinutes(5));
    }

    [Fact]
    public async Task Planning_CancelledWhileWaitingForAnotherPlanner_ThrowsAndCanBeRepeated()
    {
        var definition = Interval(MissedOccurrences.Skip);
        string connection = await SetupAsync(definition);
        await using var first = RecurrenceDatabase.Open(connection);
        await using var transaction = await first.Database.BeginTransactionAsync(Token);
        await RecurrenceDatabase.Recurrence.PlanAsync(
            first.Transaction,
            Key,
            definition.Calendar,
            definition.Missed,
            Anchor,
            10,
            Maintenance,
            Token
        );
        await using var second = RecurrenceDatabase.Open(connection);
        await using var secondTransaction = await second.Database.BeginTransactionAsync(Token);
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var blocked = RecurrenceDatabase.Recurrence.PlanAsync(
            second.Transaction,
            Key,
            definition.Calendar,
            definition.Missed,
            Anchor,
            10,
            Maintenance,
            cancelled.Token
        );
        await WaitForLockAsync(connection);
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => blocked);
        await secondTransaction.RollbackAsync(Token);
        await transaction.RollbackAsync(Token);
        await ExpectedAsync(connection);
        Assert.Equal(1, (await PlanAsync(connection, definition, Anchor)).Staged);
    }

    [Fact]
    public async Task Stop_DuringOpenPlanning_WaitsAndCancelsTheOccurrenceItCommitted()
    {
        var definition = Interval(MissedOccurrences.Skip);
        string connection = await SetupAsync(definition);
        await using var first = RecurrenceDatabase.Open(connection);
        await using var transaction = await first.Database.BeginTransactionAsync(Token);
        await RecurrenceDatabase.Recurrence.PlanAsync(
            first.Transaction,
            Key,
            definition.Calendar,
            definition.Missed,
            Anchor,
            10,
            Maintenance,
            Token
        );
        var stop = StopAsync(connection, 1);
        await WaitForLockAsync(connection);
        await transaction.CommitAsync(Token);
        Assert.Equal(new(1, false), await stop);
        Assert.Equal(new(0, 0, false), await PlanAsync(connection, definition, Anchor.AddDays(1)));
        await using var read = RecurrenceDatabase.Open(connection);
        Assert.Equal(
            DueIntentState.Cancelled,
            (await read.Set<DueIntentRow>().SingleAsync(Token)).State
        );
    }

    [Fact]
    public async Task Stop_DuringAnOpenRelease_WaitsAndKeepsTheReleasedMessage()
    {
        var definition = Interval(MissedOccurrences.Skip);
        string connection = await SetupAsync(definition);
        await PlanAsync(connection, definition, Anchor);
        await using var release = RecurrenceDatabase.Open(connection);
        await using var transaction = await release.Database.BeginTransactionAsync(Token);
        Assert.Single(
            await RecurrenceDatabase.DueIntents.ReleaseAsync(
                release.Transaction,
                Key.ScopeKey,
                Anchor.AddMinutes(5),
                1,
                Token
            )
        );
        var stop = StopAsync(connection, 1);
        await WaitForLockAsync(connection);
        await transaction.CommitAsync(Token);
        Assert.Equal(new(0, false), await stop);
        await using var read = RecurrenceDatabase.Open(connection);
        Assert.Equal(
            DueIntentState.Released,
            (await read.Set<DueIntentRow>().SingleAsync(Token)).State
        );
        Assert.Equal(
            RecurringIntentState.Stopped,
            (await read.Set<RecurringIntentRow>().SingleAsync(Token)).State
        );
        Assert.Equal(1, await read.Set<OutboxRow>().CountAsync(Token));
    }

    private sealed class LoseResponse : DbTransactionInterceptor
    {
        public override Task TransactionCommittedAsync(
            DbTransaction transaction,
            TransactionEndEventData eventData,
            CancellationToken cancellationToken = default
        ) => throw new IOException("Native commit completed; acknowledgement was lost.");
    }
}
