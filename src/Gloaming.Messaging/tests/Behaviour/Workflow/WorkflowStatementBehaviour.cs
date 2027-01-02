using Gloaming.Tests.Infrastructure;

namespace Gloaming.Messaging.WorkflowBehaviour;

// Each statement of a workflow call by itself, which the database fails after the caller cancelled.
// The parameter has how many statements each operation runs.
public abstract class WorkflowStatementBehaviour(
    WorkflowHarness harness,
    IReadOnlyDictionary<string, int> statements
) : WorkflowSuite(harness)
{
    // The unknown workflow is one that no committed start made, so its reply waits for an open start.
    public static TheoryData<string> Operations { get; } =
        new("start", "reply", "reply to an unknown workflow", "read", "retention");

    // Opens a session to the database that fails a chosen statement.
    protected abstract Task<FailingSession> OpenFailingAsync(string connection);

    [Theory]
    [MemberData(nameof(Operations))]
    public async Task Operation_CancelledAsAStatementFails_ThrowsTheCallersCancellationAndWritesNothing(
        string operation
    )
    {
        string database = await Database();
        var methods = new WorkspaceMethods();
        var started = await Start(database, methods, new(Guid.NewGuid()));

        for (int statement = 1; statement <= statements[operation]; statement++)
        {
            await using var session = await OpenFailingAsync(database);
            using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);

            var thrown = await FailAtAsync(session, started, operation, statement, caller);

            string at = $"{operation}, statement {statement}: {thrown}";
            Assert.True(thrown?.GetType() == typeof(OperationCanceledException), at);
            var cancelled = (OperationCanceledException)thrown;
            Assert.True(caller.Token == cancelled.CancellationToken, at);
            Assert.True(session.Caused(cancelled.InnerException), at);
        }

        await AssertStored(database, methods, started.Key, started, 1);
        await using var observer = Context(database);
        Assert.Equal(1, await Stored(observer));
    }

    // A lock timeout is a DbException too, and a caller who did not cancel must see it.
    [Theory]
    [MemberData(nameof(Operations))]
    public async Task Operation_FailingAtAStatementWithoutCancellation_ThrowsTheDriversException(
        string operation
    )
    {
        string database = await Database();
        var started = await Start(database, new WorkspaceMethods(), new(Guid.NewGuid()));

        for (int statement = 1; statement <= statements[operation]; statement++)
        {
            await using var session = await OpenFailingAsync(database);

            var thrown = await FailAtAsync(session, started, operation, statement, caller: null);

            Assert.True(session.Caused(thrown), $"{operation}, statement {statement}: {thrown}");
        }

        // The operation has no further statement, which the cases above would leave out.
        await using var last = await OpenFailingAsync(database);
        var end = await FailAtAsync(
            last,
            started,
            operation,
            statements[operation] + 1,
            caller: null
        );
        Assert.False(last.Caused(end), end?.ToString());
    }

    private async Task<Exception?> FailAtAsync(
        FailingSession session,
        WorkflowSnapshot<WorkspaceState> started,
        string operation,
        int statement,
        CancellationTokenSource? caller
    )
    {
        var workflow = Runner(new WorkspaceMethods());
        var unknown = started with { Key = new(Guid.NewGuid()) };
        var token = caller?.Token ?? Token;
        await using var transaction = await session.BeginAsync(Token);
        session.FailAt(statement, caller);
        var thrown = await Record.ExceptionAsync(() =>
            operation switch
            {
                "start" => workflow.StartAsync(transaction, unknown.Key, new("workspace"), token),
                "reply" => ReplyAsync(started),
                "read" => workflow.ReadAsync(transaction, started.Key, token),
                "retention" => Retention()
                    .DeleteCompletedBatchAsync(
                        transaction,
                        "workspace",
                        DateTimeOffset.UtcNow,
                        1,
                        token
                    ),
                _ => ReplyAsync(unknown),
            }
        );
        // The rollback runs.
        session.FailAt(0, caller: null);
        return thrown;

        Task ReplyAsync(WorkflowSnapshot<WorkspaceState> to) =>
            workflow.HandleReplyAsync(transaction, to.Key, Reply(to, true), token);
    }
}
