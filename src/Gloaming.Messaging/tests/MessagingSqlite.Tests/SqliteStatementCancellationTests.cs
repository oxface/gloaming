using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.Data.Sqlite;

namespace Gloaming.Messaging.Sqlite.Tests;

// The shared statements, and the cases that only Microsoft.Data.Sqlite has: it steps through the rows
// itself, and refuses a cancelled token with a cancellation that doesn't carry it.
public sealed class SqliteStatementCancellationTests()
    : CancelledStatementBehaviour<BillingStore>(Statements)
{
    // A dispatch and most writes begin with the statement that takes the write lock.
    private static readonly Dictionary<string, int> Statements = new()
    {
        ["enqueue"] = 1,
        ["dispatch"] = 2,
        ["list outbox"] = 1,
        ["get outbox"] = 1,
        ["redrive outbox"] = 1,
        ["discard outbox"] = 1,
        ["backlog"] = 1,
        ["inbox backlog"] = 1,
        ["due-intent backlog"] = 1,
        ["delete completed"] = 1,
        ["receive"] = 1,
        ["receive again"] = 2,
        ["process"] = 3,
        ["list inbox"] = 1,
        ["get inbox"] = 1,
        ["redrive inbox"] = 1,
        ["discard inbox"] = 1,
        ["delete processed"] = 1,
        ["stage"] = 1,
        ["suppress"] = 3,
        ["suppress pending"] = 2,
        ["release"] = 1,
        ["delete closed"] = 1,
        ["register set"] = 2,
        ["complete set"] = 10,
        ["time out set"] = 7,
        ["register recurrence"] = 1,
        ["plan recurrence"] = 4,
        ["stop recurrence"] = 5,
    };

    [Theory]
    [InlineData("list outbox")]
    [InlineData("list inbox")]
    [InlineData("dispatch")]
    public async Task Operation_CancelledAsItsSecondRowFails_ThrowsTheCallersCancellation(
        string operation
    )
    {
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);

        var cancelled = await Assert.ThrowsAsync<OperationCanceledException>(() =>
            RunAsync(
                operation,
                connection => connection.FailAt(Statements[operation], caller, afterFirstRow: true),
                caller.Token
            )
        );

        Assert.Equal(caller.Token, cancelled.CancellationToken);
        Assert.True(FailingSqliteConnection.Caused(cancelled.InnerException));
    }

    // A lock timeout is a SqliteException too, and a caller who did not cancel must see it.
    [Theory]
    [InlineData("list outbox")]
    [InlineData("list inbox")]
    [InlineData("dispatch")]
    public async Task Operation_FailingAtItsSecondRowWithoutCancellation_ThrowsTheDriversException(
        string operation
    )
    {
        var failure = await Assert.ThrowsAsync<SqliteException>(() =>
            RunAsync(
                operation,
                connection =>
                    connection.FailAt(Statements[operation], caller: null, afterFirstRow: true),
                Token
            )
        );

        Assert.True(FailingSqliteConnection.Caused(failure));
    }

    // The statements that another one with the token follows.
    public static TheoryData<string, int> StatementsBeforeAnother
    {
        get
        {
            var statements = new TheoryData<string, int>();
            foreach (var (operation, count) in Statements)
                for (int statement = 1; statement < count; statement++)
                    statements.Add(operation, statement);

            return statements;
        }
    }

    // The statement itself succeeds, and the driver refuses the token at the next one with a
    // cancellation that doesn't carry it.
    [Theory]
    [MemberData(nameof(StatementsBeforeAnother))]
    public async Task Operation_CancelledBetweenTwoStatements_ThrowsTheCallersCancellation(
        string operation,
        int statement
    )
    {
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);

        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            RunAsync(
                operation,
                connection => connection.CancelDuring(statement, caller),
                caller.Token
            )
        );

        Assert.Equal(caller.Token, cancelled.CancellationToken);
    }

    protected override async Task<SchedulingHarness<BillingStore>> HarnessAsync() =>
        await SqliteScheduling.CreateAsync<BillingStore>();

    protected override async Task<FailingSession> OpenFailingAsync(
        SchedulingHarness<BillingStore> harness
    ) =>
        await FailingSqliteSession.OpenAsync(
            ((SqliteBilling.Harness<BillingStore>)harness.Storage).Connection,
            Token
        );

    // Arms the connection when the next statement is the operation's first.
    private async Task RunAsync(
        string operation,
        Action<FailingSqliteConnection> arm,
        CancellationToken token
    )
    {
        await using var harness = await HarnessAsync();
        var seeded = await SeedAsync(harness);
        await using var connection = new FailingSqliteConnection(
            harness.Storage.Reads.ConnectionString
        );
        await connection.OpenAsync(Token);
        if (Dispatches(operation))
        {
            // The dispatch claims this message too, which is its second row.
            await harness.CommitAsync(transaction =>
                harness.Storage.Outbox.EnqueueAsync(transaction, Message(), Token)
            );
            arm(connection);
            await DispatchAsync(harness, connection, token);
            return;
        }

        await using var transaction = connection.BeginTransaction(deferred: true);
        arm(connection);
        await RunAsync(harness, seeded, operation, transaction, token);
    }
}
