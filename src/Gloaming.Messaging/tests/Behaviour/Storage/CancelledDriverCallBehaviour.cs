using System.Data.Common;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.Messaging.StorageBehaviour;

// A driver reports a command cancelled on the server in several ways, and the moment decides which.
// On a server that is a race, so these tests use a connection that reports each of them on demand, at
// each kind of call that the storage operations and the table verification make. Nobody opens the
// harness.
public abstract class CancelledDriverCallBehaviour<TStore>(
    StorageHarness<TStore> unopened,
    CancelledDriver driver
) : StorageSuite<TStore>
{
    // The kinds of driver call at which each operation is cancelled. The connection has no rows, so an
    // operation ends with its first read.
    protected abstract IReadOnlyDictionary<string, DriverCall[]> Calls { get; }

    // Verifies the outbox table with the database's package.
    protected abstract Task VerifyOutboxTableAsync(
        DbConnection connection,
        CancellationToken cancellationToken
    );

    [Theory]
    [MemberData(
        nameof(CancelledDriverCall.Cancellations),
        MemberType = typeof(CancelledDriverCall)
    )]
    public async Task Operation_CancelledDuringADriverCall_ThrowsTheCallersCancellation(
        string operation,
        string report
    )
    {
        foreach (var at in Calls[operation])
            await CancelledDriverCall.AssertCancellationAsync(
                driver,
                at,
                report,
                (connection, caller) => RunAsync(connection, operation, caller)
            );
    }

    [Theory]
    [MemberData(nameof(CancelledDriverCall.Operations), MemberType = typeof(CancelledDriverCall))]
    public async Task Operation_FailingAtADriverCallWithoutCancellation_ThrowsTheDriversException(
        string operation
    )
    {
        foreach (var at in Calls[operation])
            await CancelledDriverCall.AssertFailureAsync(driver, at, (connection, token) =>
                RunAsync(connection, operation, token)
            );
    }

    private async Task RunAsync(DbConnection connection, string operation, CancellationToken caller)
    {
        if (operation == "dispatch")
        {
            await unopened
                .Dispatcher(new RecordingPublisher())
                .DispatchNextAsync(connection, caller);
            return;
        }

        if (operation == "verify")
        {
            await VerifyOutboxTableAsync(connection, caller);
            return;
        }

        await using var transaction = await connection.BeginTransactionAsync(Token);
        await (
            operation switch
            {
                "process" => unopened
                    .Processor()
                    .ProcessNextAsync(
                        transaction,
                        Subscription,
                        new RecordingHandler<TStore>(),
                        caller
                    ),
                "enqueue" => unopened.Outbox.EnqueueAsync(transaction, Message(), caller),
                "receive" => unopened.Inbox.ReceiveAsync(
                    transaction,
                    Subscription,
                    Incoming(),
                    caller
                ),
                "list" => unopened.InboxDeadLetters.ListAsync(
                    transaction,
                    Subscription,
                    Producer,
                    new DeadLetterQuery(),
                    caller
                ),
                "get inbox" => unopened.InboxDeadLetters.GetAsync(
                    transaction,
                    Subscription,
                    Producer,
                    Guid.NewGuid(),
                    caller
                ),
                "get outbox" => unopened.OutboxDeadLetters.GetAsync(
                    transaction,
                    Route,
                    Guid.NewGuid(),
                    caller
                ),
                _ => (Task)unopened.BacklogAsync(transaction, Route, caller),
            }
        );
    }
}
