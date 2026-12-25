using Gloaming.Messaging.StorageBehaviour;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace Gloaming.Messaging.Sqlite.Tests;

// The shared cancellations, and the two worker steps when the token is cancelled during a wait for the
// write lock. Microsoft.Data.Sqlite doesn't end that wait, but a stopping worker must still see a
// cancellation. The other operations let the driver's exception through, as the README says.
public sealed class SqliteCancellationTests : CancellationBehaviour<SqliteCancellationTests.Billing>
{
    public sealed class Billing;

    protected override async Task<StorageHarness<Billing>> HarnessAsync() =>
        await SqliteCaller.CreateAsync<Billing>(deferred: true);

    // The driver waits for another writer's lock until the command timeout. The token is cancelled
    // while the operation's first statement is compiled, which is after the driver looked at it.
    [Theory]
    [InlineData("dispatch")]
    [InlineData("process")]
    public async Task WorkerStep_CancelledWhileItWaitsForTheWriteLock_ThrowsTheCallersCancellation(
        string operation
    )
    {
        await using var harness = await HarnessAsync();
        await using var writer = await harness.BeginAsync();
        await harness.Outbox.EnqueueAsync(writer.Transaction, Message(), Token);
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);

        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            operation == "dispatch"
                ? DispatchAsync(harness, caller)
                : InTransactionAsync(harness, operation, caller)
        );
        Assert.Equal(caller.Token, cancelled.CancellationToken);
    }

    private static async Task DispatchAsync(
        StorageHarness<Billing> harness,
        CancellationTokenSource caller
    )
    {
        var connection = (SqliteConnection)await harness.DispatchConnectionAsync();
        connection.DefaultTimeout = 1;
        CancelOnCompile(connection, caller);
        await harness
            .Dispatcher(new RecordingPublisher())
            .DispatchNextAsync(connection, caller.Token);
    }

    private static async Task InTransactionAsync(
        StorageHarness<Billing> harness,
        string operation,
        CancellationTokenSource caller
    )
    {
        await using var transaction = await harness.BeginAsync();
        var connection = (SqliteConnection)transaction.Transaction.Connection!;
        connection.DefaultTimeout = 1;
        CancelOnCompile(connection, caller);
        await InTransactionAsync(harness, operation, transaction.Transaction, caller.Token);
    }

    private static void CancelOnCompile(
        SqliteConnection connection,
        CancellationTokenSource caller
    ) =>
        raw.sqlite3_set_authorizer(
            connection.Handle,
            (object _, int _, utf8z _, utf8z _, utf8z _, utf8z _) =>
            {
                caller.Cancel();
                return raw.SQLITE_OK;
            },
            null!
        );
}
