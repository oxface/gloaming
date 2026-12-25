using Gloaming.Tests.Infrastructure;

namespace Gloaming.Messaging.SqlServer.IntegrationTests;

// The verification reads the live table with locks, so it waits for a migration that is not
// committed.
public sealed class TableVerificationCancellationTests(SqlServerFixture sqlServer)
    : SqlServerProof(sqlServer)
{
    [Fact]
    public async Task TableVerification_CancelledWhileItWaitsForAMigration_ThrowsOperationCanceled()
    {
        await using var migration = await Harness.BeginAsync();
        await ExecuteAsync(
            $"ALTER TABLE {Harness.InboxTable} ADD region int NULL",
            migration.Transaction
        );
        await using var connection = await Harness.OpenAsync();
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);

        var waiting = SqlServerMessagingSchema.VerifyInboxTableAsync(
            connection,
            SqlServerBilling.Inbox,
            caller.Token
        );
        await Harness.WaitForBlockedSessionAsync(connection.ServerProcessId);
        await caller.CancelAsync();

        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        Assert.Equal(caller.Token, cancelled.CancellationToken);
    }

    [Fact]
    public async Task TableVerification_WithACancelledToken_ThrowsTheCallersCancellation()
    {
        await using var connection = await Harness.OpenAsync();
        using var caller = new CancellationTokenSource();
        await caller.CancelAsync();

        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            SqlServerMessagingSchema.VerifyInboxTableAsync(
                connection,
                SqlServerBilling.Inbox,
                caller.Token
            )
        );
        Assert.Equal(caller.Token, cancelled.CancellationToken);
    }
}
