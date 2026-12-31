using System.Data.Common;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.Messaging.StorageBehaviour;

// A driver reports a command cancelled on the server in several ways, and the moment decides which.
// On a server that is a race, so these tests use a connection that reports each of them on demand, at
// each kind of call that the storage operations and the table verification make. Nobody opens the
// harness.
//
// SQLite does not derive this class. Microsoft.Data.Sqlite can't cancel a running statement;
// CancelledStatementBehaviour covers how its statements fail. The disposal of its reader takes no
// token and drops the errors of statements that the reader had not reached. It can throw only the
// SqliteException for what sqlite3_reset reports about the current statement, and that has no
// failure of its own when the statement runs in a transaction or was read to its end.
public abstract class CancelledDriverCallBehaviour<TStore>(
    StorageHarness<TStore> unopened,
    CancelledDriver driver
) : StorageSuite<TStore>
{
    // The kinds of driver call at which each operation is cancelled. The connection has no rows, so an
    // operation ends with its first read.
    protected abstract IReadOnlyDictionary<string, DriverCall[]> Calls { get; }

    // Reads a workflow with the database's package.
    protected abstract Task ReadWorkflowAsync(
        DbTransaction transaction,
        CancellationToken cancellationToken
    );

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
                .DispatchAsync(connection, 1, caller);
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
                    .ProcessAsync(
                        transaction,
                        Subscription,
                        new RecordingHandler<TStore>(),
                        batchSize: 1,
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
                "discard inbox" => unopened.InboxDeadLetters.DiscardAsync(
                    transaction,
                    Subscription,
                    Producer,
                    Guid.NewGuid(),
                    Guid.NewGuid(),
                    1,
                    caller
                ),
                "discard outbox" => unopened.OutboxDeadLetters.DiscardAsync(
                    transaction,
                    Route,
                    Guid.NewGuid(),
                    1,
                    caller
                ),
                "inbox backlog" => unopened.InboxBacklogAsync(transaction, caller),
                "read workflow" => ReadWorkflowAsync(transaction, caller),
                _ => (Task)unopened.BacklogAsync(transaction, Route, caller),
            }
        );
    }
}
