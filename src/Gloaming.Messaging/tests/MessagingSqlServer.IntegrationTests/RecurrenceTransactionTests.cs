using System.Data;
using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.Messaging.SqlServer.IntegrationTests;

// The transactions that recurrence accepts, the wait for an open registration, which PostgreSQL
// doesn't have, and a token that is cancelled while a statement other than the shared one waits.
public sealed class RecurrenceTransactionTests(SqlServerFixture sqlServer)
    : RecurrenceSuite<BillingStore>
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    [Theory]
    [InlineData(IsolationLevel.ReadUncommitted)]
    [InlineData(IsolationLevel.RepeatableRead)]
    [InlineData(IsolationLevel.Serializable)]
    [InlineData(IsolationLevel.Snapshot)]
    public async Task RecurrenceOperations_OutsideReadCommitted_AreRejectedExceptRegistering(
        IsolationLevel isolation
    )
    {
        await using var harness = await SqlServerScheduling.CreateAsync<BillingStore>(sqlServer);
        await harness.ExecuteAsync("ALTER DATABASE CURRENT SET ALLOW_SNAPSHOT_ISOLATION ON");
        var key = Generation();
        await using var session = await harness.Server.OpenAsync();
        await using var transaction = await session.BeginTransactionAsync(isolation, Token);

        await RegisterAsync(harness, transaction, key);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            PlanAsync(harness, transaction, key)
        );
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            harness.Recurrence.StopAsync(transaction, key, 1, Token)
        );
        await transaction.CommitAsync(Token);

        Assert.Equal(1L, await harness.CountAsync(harness.GenerationTable, "state = 1"));
        Assert.Equal(0L, await harness.CountAsync(harness.DueIntentTable));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Planning_DuringAnOpenRegistration_WaitsAndPlansTheCommittedGeneration(
        bool readCommittedSnapshot
    )
    {
        await using var harness = await SqlServerScheduling.CreateAsync<BillingStore>(
            sqlServer,
            readCommittedSnapshot
        );
        var key = Generation();
        await using var registration = await harness.Storage.BeginAsync();
        await RegisterAsync(harness, registration.Transaction, key);

        var planning = PlanAsync(harness, key);
        await harness.WaitUntilBlockedAsync(planning);
        await registration.CommitAsync();

        Assert.Equal(new(1, 0, false), await planning.WaitAsync(Bound, Token));
    }

    // Another transaction has registered the same generation and not ended.
    [Fact]
    public async Task Registering_CancelledWhileItWaits_ReportsTheCallersCancellation()
    {
        await using var harness = await SqlServerScheduling.CreateAsync<BillingStore>(sqlServer);
        var key = Generation();
        await using var holder = await harness.Storage.BeginAsync();
        await RegisterAsync(harness, holder.Transaction, key);

        await using var transaction = await harness.Storage.BeginAsync();
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var waiting = RegisterAsync(harness, transaction.Transaction, key, caller.Token);
        await harness.WaitUntilBlockedAsync(transaction);

        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CancelledWait.CancelAsync(waiting, caller)
        );
        Assert.Equal(caller.Token, cancelled.CancellationToken);
    }

    // The update lock of the read is granted beside a reader that keeps its shared lock, and the
    // write then waits for that reader.
    [Fact]
    public async Task Stop_CancelledWhileItsWriteWaits_ReportsTheCallersCancellation()
    {
        await using var harness = await SqlServerScheduling.CreateAsync<BillingStore>(sqlServer);
        var key = await RegisteredAsync(harness);
        await using var reader = await harness.Storage.BeginAsync();
        await harness.ExecuteAsync(
            $"DECLARE @state int; SELECT @state = state FROM {harness.GenerationTable} WITH (REPEATABLEREAD)",
            reader
        );

        await using var transaction = await harness.Storage.BeginAsync();
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var waiting = harness.Recurrence.StopAsync(transaction.Transaction, key, 1, caller.Token);
        await harness.WaitUntilBlockedAsync(transaction);

        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CancelledWait.CancelAsync(waiting, caller)
        );
        Assert.Equal(caller.Token, cancelled.CancellationToken);
    }
}
