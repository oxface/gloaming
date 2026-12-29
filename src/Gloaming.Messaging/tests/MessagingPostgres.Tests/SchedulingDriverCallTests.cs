using System.Data.Common;
using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Messaging.WorkflowBehaviour;
using Gloaming.Tests.Infrastructure;
using Npgsql;

namespace Gloaming.Messaging.Postgres.Tests;

// The driver calls of the due-intent, contribution-set, recurrence and workflow stores that a failing
// statement doesn't reach by itself: a row that is read after its statement ran, the close of a reader,
// and the savepoint around a workflow method, which Npgsql sends with the next statement.
public sealed class SchedulingDriverCallTests : SchedulingSuite<BillingStore>
{
    private static readonly CancelledNpgsql Driver = new();

    public static TheoryData<string, DriverCall> Calls { get; } =
        new()
        {
            { "release", DriverCall.Read },
            { "complete set", DriverCall.Read },
            { "stop recurrence", DriverCall.Read },
            { "release", DriverCall.Close },
            { "complete set", DriverCall.Close },
            { "stop recurrence", DriverCall.Close },
            { "start workflow", DriverCall.Savepoint },
        };

    public static TheoryData<string, DriverCall, string> CancelledCalls
    {
        get
        {
            var cancelled = new TheoryData<string, DriverCall, string>();
            foreach (string report in CancelledDriver.Reports)
            foreach (var (operation, at) in Calls.Select(row => row.Data))
                cancelled.Add(operation, at, report);

            return cancelled;
        }
    }

    [Theory]
    [MemberData(nameof(CancelledCalls))]
    public Task Operation_CancelledDuringADriverCall_ThrowsTheCallersCancellation(
        string operation,
        DriverCall at,
        string report
    ) =>
        CancelledDriverCall.AssertCancellationAsync(Driver, at, report, (connection, caller) =>
            RunAsync(connection, operation, caller)
        );

    [Theory]
    [MemberData(nameof(Calls))]
    public Task Operation_FailingAtADriverCallWithoutCancellation_ThrowsTheDriversException(
        string operation,
        DriverCall at
    ) =>
        CancelledDriverCall.AssertFailureAsync(Driver, at, (connection, token) =>
            RunAsync(connection, operation, token)
        );

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Read_WhoseReaderFailsToCloseToo_ThrowsTheFailureOfTheRead(bool cancelled)
    {
        var failure = Driver.Create("failed command");
        using var caller = new CancellationTokenSource();
        await using var connection = new CancelledConnection(
            cancelled ? caller : null,
            DriverCall.Read,
            failure,
            Driver,
            closeFailure: Driver.Create("cancelled command")
        );

        var thrown = await Record.ExceptionAsync(() =>
            RunAsync(connection, "release", caller.Token)
        );

        Assert.Same(
            failure,
            cancelled ? Assert.IsType<OperationCanceledException>(thrown).InnerException : thrown
        );
    }

    // Npgsql checks the transaction before it returns the savepoint's task.
    [Fact]
    public async Task Savepoint_FailingBeforeItsTask_ThrowsTheCallersCancellation()
    {
        var failure = Driver.Create("InvalidOperationException");
        using var caller = new CancellationTokenSource();
        await using var connection = new CancelledConnection(
            caller,
            DriverCall.Savepoint,
            failure,
            Driver,
            beforeItsTask: true
        );

        var thrown = await Record.ExceptionAsync(() =>
            RunAsync(connection, "start workflow", caller.Token)
        );

        var cancelled = Assert.IsType<OperationCanceledException>(thrown);
        Assert.Equal(caller.Token, cancelled.CancellationToken);
        Assert.Same(failure, cancelled.InnerException);
    }

    // Nobody opens this harness.
    protected override Task<SchedulingHarness<BillingStore>> HarnessAsync() =>
        Task.FromResult<SchedulingHarness<BillingStore>>(
            new PostgresScheduling.Harness<BillingStore>(
                new NpgsqlHarness<BillingStore>("Host=unopened", new NpgsqlConnection())
            )
        );

    private async Task RunAsync(DbConnection connection, string operation, CancellationToken caller)
    {
        await using var unopened = await HarnessAsync();
        await using var transaction = await connection.BeginTransactionAsync(Token);
        var workflow = new PostgresWorkflow<BillingStore, SetupWorkspace, WorkspaceState>(
            new("billing", "processes"),
            unopened.Storage.Outbox,
            new WorkspaceMethods().Define()
        );
        await (
            operation switch
            {
                "release" => unopened.DueIntents().ReleaseAsync(transaction, Scope, Due, 1, caller),
                "complete set" => unopened
                    .ContributionSets()
                    .AddAsync(transaction, Set(), "ana", Value(), caller),
                "stop recurrence" => unopened.Recurrence.StopAsync(
                    transaction,
                    new(Scope, Guid.NewGuid(), Guid.NewGuid()),
                    1,
                    caller
                ),
                _ => (Task)
                    workflow.StartAsync(transaction, new(Guid.NewGuid()), new("workspace"), caller),
            }
        );
    }
}
