using System.Text.Json;
using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.Messaging.SqlServer.IntegrationTests;

// SqlClient reports a command cancelled on the server in several ways, and the moment decides which.
// On a server that is a race, so these tests use a connection that reports each of them on demand, at
// each kind of call that the storage operations and the table verification make.
public sealed class CancelledDriverCallTests
{
    private static readonly StorageTable Table = new("billing", "messages");

    private static readonly JsonElement Payload = JsonSerializer.SerializeToElement(new { });

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public static TheoryData<string, SqlClientCall> Calls { get; } =
        new()
        {
            { "dispatch", SqlClientCall.TransactionCheck },
            { "dispatch", SqlClientCall.Reader },
            { "dispatch", SqlClientCall.Read },
            { "process", SqlClientCall.Reader },
            { "process", SqlClientCall.Read },
            { "enqueue", SqlClientCall.NonQuery },
            { "receive", SqlClientCall.Scalar },
            { "receive", SqlClientCall.Reader },
            { "receive", SqlClientCall.Read },
            { "list", SqlClientCall.Reader },
            { "list", SqlClientCall.Read },
            { "get inbox", SqlClientCall.Reader },
            { "get inbox", SqlClientCall.Read },
            { "get outbox", SqlClientCall.Reader },
            { "get outbox", SqlClientCall.Read },
            { "backlog", SqlClientCall.Reader },
            { "backlog", SqlClientCall.Read },
            { "verify", SqlClientCall.TransactionCheck },
            { "verify", SqlClientCall.NonQuery },
            { "verify", SqlClientCall.Scalar },
            { "verify", SqlClientCall.Reader },
            { "verify", SqlClientCall.Read },
            { "verify", SqlClientCall.NextResult },
            { "verify", SqlClientCall.ReadNextResult },
        };

    public static TheoryData<string, SqlClientCall, string> CancelledCalls
    {
        get
        {
            var cancelled = new TheoryData<string, SqlClientCall, string>();
            foreach (string failure in SqlClientCancellation.All)
            foreach (var (operation, at) in Calls.Select(row => row.Data))
                cancelled.Add(operation, at, failure);

            return cancelled;
        }
    }

    [Theory]
    [MemberData(nameof(CancelledCalls))]
    public async Task Operation_CancelledDuringADriverCall_ThrowsTheCallersCancellation(
        string operation,
        SqlClientCall at,
        string reported
    )
    {
        var failure = SqlClientCancellation.Create(reported);
        using var caller = new CancellationTokenSource();
        await using var connection = new CancelledSqlConnection(caller, at, failure);

        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            RunAsync(connection, operation, caller.Token)
        );

        Assert.Equal(caller.Token, cancelled.CancellationToken);
        Assert.Same(failure, cancelled.InnerException);
    }

    // A lock timeout or a missing right is a SqlException too, and the caller must see it.
    [Theory]
    [MemberData(nameof(Calls))]
    public async Task Operation_FailingAtADriverCallWithoutCancellation_ThrowsTheDriversException(
        string operation,
        SqlClientCall at
    )
    {
        var failure = SqlClientCancellation.Create("SqlException 3980");
        await using var connection = new CancelledSqlConnection(caller: null, at, failure);

        var thrown = await Record.ExceptionAsync(() => RunAsync(connection, operation, Token));

        Assert.Same(failure, thrown);
    }

    private static async Task RunAsync(
        CancelledSqlConnection connection,
        string operation,
        CancellationToken caller
    )
    {
        if (operation == "dispatch")
        {
            await new SqlServerOutboxDispatcher<CancelledDriverCallTests>(
                Table,
                new RecordingPublisher(),
                new OutboxDispatchOptions()
            ).DispatchNextAsync(connection, caller);
            return;
        }

        if (operation == "verify")
        {
            await SqlServerMessagingSchema.VerifyOutboxTableAsync(connection, Table, caller);
            return;
        }

        var transaction = await connection.BeginTransactionAsync(Token);
        await (
            operation switch
            {
                "process" => new SqlServerInboxProcessor<CancelledDriverCallTests>(
                    Table,
                    TimeSpan.Zero
                ).ProcessNextAsync(
                    transaction,
                    "billing",
                    new RecordingHandler<CancelledDriverCallTests>(),
                    caller
                ),
                "enqueue" => new SqlServerOutbox<CancelledDriverCallTests>(Table).EnqueueAsync(
                    transaction,
                    new(Guid.NewGuid(), "billing", "billing", 1, Payload),
                    caller
                ),
                "receive" => new SqlServerInbox<CancelledDriverCallTests>(Table).ReceiveAsync(
                    transaction,
                    "billing",
                    new(Guid.NewGuid(), "orders", "orders.placed", 1, Payload),
                    caller
                ),
                "list" => new SqlServerInboxDeadLetters<CancelledDriverCallTests>(Table).ListAsync(
                    transaction,
                    "billing",
                    "orders",
                    new(),
                    caller
                ),
                "get inbox" => new SqlServerInboxDeadLetters<CancelledDriverCallTests>(
                    Table
                ).GetAsync(transaction, "billing", "orders", Guid.NewGuid(), caller),
                "get outbox" => new SqlServerOutboxDeadLetters<CancelledDriverCallTests>(
                    Table
                ).GetAsync(transaction, "billing", Guid.NewGuid(), caller),
                "backlog" => SqlServerOutboxDiagnostics.ReadBacklogAsync(
                    transaction,
                    Table,
                    "billing",
                    caller
                ),
                _ => throw new ArgumentOutOfRangeException(nameof(operation)),
            }
        );
    }
}
