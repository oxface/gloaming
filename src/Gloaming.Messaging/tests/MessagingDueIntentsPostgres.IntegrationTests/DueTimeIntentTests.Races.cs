using Gloaming.Messaging.DueTimeProof;
using Gloaming.Messaging.TestSupport;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Messaging.DueIntentsPostgres.IntegrationTests;

public sealed partial class DueTimeIntentTests
{
    [Fact]
    public async Task CompetingReleasersSkipLockedWorkWithoutDuplicatingItsOutbox()
    {
        string connection = await SetupAsync();
        await OpenAsync(connection, Guid.NewGuid());
        await OpenAsync(connection, Guid.NewGuid());
        await using var first = PersonnelContext(connection);
        await using var transaction = await first.Database.BeginTransactionAsync(Token);
        Guid selected = Assert.Single(
            await NativeDueIntents.ReleaseAsync(first, Scope, Due, 1, Token)
        );
        Guid other = Assert.Single(await ReleaseAsync(connection, Due));
        Assert.NotEqual(selected, other);
        await first.SaveChangesAsync(Token);
        await transaction.CommitAsync(Token);
        Assert.Empty(await ReleaseAsync(connection, Due));
        await using var read = PersonnelContext(connection);
        Assert.Equal(2, await read.Set<OutboxRow>().CountAsync(Token));
        Assert.Equal(
            2,
            await read.Set<DueIntent>().CountAsync(row => row.State == IntentState.Released, Token)
        );
    }

    [Fact]
    public async Task CancellationHoldingTheIntentLockSuppressesSelectionBeforeCommit()
    {
        string connection = await SetupAsync();
        Guid id = Guid.NewGuid();
        await OpenAsync(connection, id);
        await using var canceller = PersonnelContext(connection);
        await using var transaction = await canceller.Database.BeginTransactionAsync(Token);
        Assert.Equal(
            Suppression.Suppressed,
            await Personnel.FinishAsync(canceller, Scope, id, CaseStatus.Cancelled, Token)
        );
        Assert.Empty(await ReleaseAsync(connection, Due));
        await canceller.SaveChangesAsync(Token);
        await transaction.CommitAsync(Token);
        Assert.Empty(await ReleaseAsync(connection, Due));
        await using var read = PersonnelContext(connection);
        Assert.Equal(0, await read.Set<OutboxRow>().CountAsync(Token));
        Assert.Equal(IntentState.Cancelled, (await read.Set<DueIntent>().SingleAsync(Token)).State);
    }

    [Fact]
    public async Task CancellationRacingLockedReleaseWaitsAndReportsTooLate()
    {
        string connection = await SetupAsync();
        Guid id = Guid.NewGuid();
        await OpenAsync(connection, id);
        await using var releaser = PersonnelContext(connection);
        await using var transaction = await releaser.Database.BeginTransactionAsync(Token);
        Assert.Single(await NativeDueIntents.ReleaseAsync(releaser, Scope, Due, 1, Token));
        var cancellation = WriteAsync(connection, database =>
            Personnel.FinishAsync(database, Scope, id, CaseStatus.Cancelled, Token)
        );
        await WaitForBlockedAsync(connection);
        Assert.False(cancellation.IsCompleted);
        await releaser.SaveChangesAsync(Token);
        await transaction.CommitAsync(Token);
        Assert.Equal(Suppression.AlreadyReleased, await cancellation);
        await using var read = PersonnelContext(connection);
        Assert.Equal(IntentState.Released, (await read.Set<DueIntent>().SingleAsync(Token)).State);
        Assert.Equal(1, await read.Set<OutboxRow>().CountAsync(Token));
    }

    [Fact]
    public async Task CancelledWaitingCallerDoesNotPretendToSuppressTheOwnersOccurrence()
    {
        string connection = await SetupAsync();
        Guid id = Guid.NewGuid();
        await OpenAsync(connection, id);
        await using var releaser = PersonnelContext(connection);
        await using var transaction = await releaser.Database.BeginTransactionAsync(Token);
        await NativeDueIntents.ReleaseAsync(releaser, Scope, Due, 1, Token);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var cancellation = WriteAsync(connection, database =>
            Personnel.FinishAsync(database, Scope, id, CaseStatus.Cancelled, stop.Token)
        );
        await WaitForBlockedAsync(connection);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancellation);
        await releaser.SaveChangesAsync(Token);
        await transaction.CommitAsync(Token);
        await using var read = PersonnelContext(connection);
        Assert.Equal(IntentState.Released, (await read.Set<DueIntent>().SingleAsync(Token)).State);
        Assert.Equal(1, await read.Set<OutboxRow>().CountAsync(Token));
    }

    [Fact]
    public async Task ExtensionRacingLockedReleaseReportsAlreadyReleasedAndReleasesOnlyTheNewOccurrence()
    {
        string connection = await SetupAsync();
        Guid id = Guid.NewGuid();
        Guid old = await OpenAsync(connection, id);
        await using var releaser = PersonnelContext(connection);
        await using var transaction = await releaser.Database.BeginTransactionAsync(Token);
        await NativeDueIntents.ReleaseAsync(releaser, Scope, Due, 1, Token);
        var extension = WriteAsync(connection, database =>
            Personnel.ReplaceAsync(database, Scope, id, "new-hr", Due.AddDays(7), Token)
        );
        await WaitForBlockedAsync(connection);
        await releaser.SaveChangesAsync(Token);
        await transaction.CommitAsync(Token);
        var replacement = await extension;
        Assert.Equal(Suppression.AlreadyReleased, replacement.Previous);
        Assert.Equal(old, OccurrenceOf(await DispatchAsync(connection)));
        Assert.Empty(await ReleaseAsync(connection, Due));
        Assert.Single(await ReleaseAsync(connection, Due.AddDays(7)));
        Assert.Equal(replacement.Occurrence, OccurrenceOf(await DispatchAsync(connection)));
    }
}
