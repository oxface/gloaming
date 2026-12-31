using System.Data.Common;
using System.Text.Json;
using System.Transactions;
using Gloaming.Json;
using Gloaming.Messaging.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Messaging.WorkflowBehaviour;

// What a start, a reply and a signal do to the stored workflow: which continuation runs, what is
// answered again from the row, and what is refused.
public abstract class WorkflowTurnBehaviour(WorkflowHarness harness) : WorkflowSuite(harness)
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SavedContinuation_OnEitherResourceBranch_RunsToCompletionWithoutReplayingStart(
        bool existing
    )
    {
        var connection = await Database();
        var methods = new WorkspaceMethods();
        var key = new WorkflowKey(Guid.NewGuid());
        var input = new SetupWorkspace("workspace", existing ? Guid.NewGuid() : null);
        var snapshot = await Start(connection, methods, key, input);
        Assert.Equal(existing ? "inspected" : "created", snapshot.ContinuationName);
        var next = await Continue(connection, methods, snapshot, true);
        Assert.Equal("activated", next.ContinuationName);
        var final = await Continue(connection, methods, next, true);
        Assert.Equal(WorkflowStatus.Completed, final.Status);
        Assert.Equal("ready", final.State.Phase);
        Assert.Equal(3, final.Version);
        Assert.Equal(
            new[] { "start", existing ? "inspected" : "created", "activated" },
            methods.Invocations
        );
        await using var fresh = Context(connection);
        var restored = await Read(fresh, Runner(methods), key);
        Assert.Equal(final, restored);
        Assert.Equal(2, await Outgoing(fresh));
    }

    // The outbox stores the database's time of each request, so the completing turn lies between the
    // last request before it and the first one after it.
    [Fact]
    public async Task CompletedAt_OfAWorkflowThatCompletesOnAReply_IsTheTimeOfThatTurn()
    {
        var connection = await Database();
        var methods = new WorkspaceMethods();
        var snapshot = await Start(connection, methods, new(Guid.NewGuid()));
        snapshot = await Continue(connection, methods, snapshot, true);
        await using var db = Context(connection);
        Assert.Equal(1, await Stored(db, "completed_at IS NULL"));

        snapshot = await Continue(connection, methods, snapshot, true);
        Assert.Equal(WorkflowStatus.Completed, snapshot.Status);
        string requests = Provider.Table(Harness.Outbox.Schema, Harness.Outbox.Name);
        Assert.Equal(
            1,
            await Stored(db, $"completed_at >= (SELECT MAX(queued_at) FROM {requests})")
        );

        await Start(connection, methods, new(Guid.NewGuid()));
        Assert.Equal(
            1,
            await Stored(db, $"completed_at <= (SELECT MAX(queued_at) FROM {requests})")
        );
        Assert.Equal(1, await Stored(db, "status = 1 AND completed_at IS NULL"));
    }

    [Fact]
    public async Task CompletedAt_OfAWorkflowThatItsStartCompletes_IsTheTimeOfThatStart()
    {
        var connection = await Database();
        var methods = new WorkspaceMethods();
        await Start(connection, methods, new(Guid.NewGuid()));
        await using (var db = Context(connection))
        {
            await using var tx = await db.Database.BeginTransactionAsync(Token);
            await Runner(CompletedAtStart())
                .StartAsync(tx.GetDbTransaction(), new(Guid.NewGuid()), new("workspace"), Token);
            await tx.CommitAsync(Token);
        }

        await using var observer = Context(connection);
        string requests = Provider.Table(Harness.Outbox.Schema, Harness.Outbox.Name);
        Assert.Equal(
            1,
            await Stored(
                observer,
                $"status = 2 AND completed_at >= (SELECT MAX(queued_at) FROM {requests})"
            )
        );

        await Start(connection, methods, new(Guid.NewGuid()));
        Assert.Equal(
            1,
            await Stored(
                observer,
                $"status = 2 AND completed_at <= (SELECT MAX(queued_at) FROM {requests})"
            )
        );
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ActivationRefusal_ForACreatedOrExistingResource_ReleasesOnlyTheCreatedOne(
        bool existing
    )
    {
        var connection = await Database();
        var methods = new WorkspaceMethods();
        var snapshot = await Start(
            connection,
            methods,
            new(Guid.NewGuid()),
            new("workspace", existing ? Guid.NewGuid() : null)
        );
        snapshot = await Continue(connection, methods, snapshot, true);
        snapshot = await Continue(connection, methods, snapshot, false);
        if (existing)
        {
            Assert.Equal(WorkflowStatus.Completed, snapshot.Status);
            Assert.Equal("activation-refused", snapshot.State.Phase);
        }
        else
        {
            Assert.Equal("released", snapshot.ContinuationName);
            snapshot = await Continue(connection, methods, snapshot, true);
            Assert.Equal("compensated", snapshot.State.Phase);
        }

        await using var db = Context(connection);
        Assert.Equal(existing ? 0 : 1, await Outgoing(db, "message_name = 'resource.release'"));
    }

    [Fact]
    public async Task Start_RepeatedForAStoredKey_ReturnsTheCurrentStateOnlyWithEqualInput()
    {
        var connection = await Database();
        var methods = new WorkspaceMethods();
        var key = new WorkflowKey(Guid.NewGuid());
        var first = await Start(connection, methods, key);
        var advanced = await Continue(connection, methods, first, true);
        var repeated = await Start(connection, methods, key);
        Assert.Equal(advanced, repeated);
        Assert.Equal(1, methods.Invocations.Count(name => name == "start"));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Start(connection, methods, key, new("different"))
        );
        await using var db = Context(connection);
        Assert.Equal(2, await Outgoing(db));
    }

    [Fact]
    public async Task Reply_WithAnEqualOutcomeUnderANewMessageId_ReturnsCurrentStateWithoutRunningAgain()
    {
        var connection = await Database();
        var methods = new WorkspaceMethods();
        var first = await Start(connection, methods, new(Guid.NewGuid()));
        var advanced = await Continue(connection, methods, first, true);
        using var payload = JsonDocument.Parse(
            $"{{\"succeeded\":true,\"resourceId\":\"{first.State.ResourceId:D}\"}}"
        );
        var duplicate = new IncomingMessage(
            Guid.NewGuid(),
            "resources",
            "resource.created",
            1,
            payload.RootElement,
            correlationId: first.Key.Id.ToString("D"),
            causationId: first.PendingCommandId!.Value.ToString("D"),
            traceParent: "diagnostic-only"
        );
        await using var db = Context(connection);
        await using var tx = await db.Database.BeginTransactionAsync(Token);
        var result = await Runner(methods)
            .HandleReplyAsync(tx.GetDbTransaction(), first.Key, duplicate, Token);
        await tx.CommitAsync(Token);
        Assert.Equal(advanced, result);
        Assert.Equal(1, methods.Invocations.Count(name => name == "created"));
        Assert.Equal(2, await Outgoing(db));
    }

    [Fact]
    public async Task Reply_ConflictingWithARetainedOutcome_IsRejectedAndChangesNothing()
    {
        var connection = await Database();
        var methods = new WorkspaceMethods();
        var first = await Start(connection, methods, new(Guid.NewGuid()));
        var advanced = await Continue(connection, methods, first, true);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            Continue(connection, methods, first, false)
        );
        await using var db = Context(connection);
        Assert.Equal(advanced, await Read(db, Runner(methods), first.Key));
        Assert.Equal(2, await Outgoing(db));
    }

    [Fact]
    public async Task OperatorRetry_WhenTheOlderRefusalArrivesAgain_StaysPendingWithTheSameResource()
    {
        var connection = await Database();
        var methods = new WorkspaceMethods();
        var first = await Start(connection, methods, new(Guid.NewGuid()));
        var activated = await Continue(connection, methods, first, true);
        var released = await Continue(connection, methods, activated, false);
        var refused = await Continue(connection, methods, released, false);
        Assert.Equal(WorkflowStatus.AwaitingInput, refused.Status);
        WorkflowSnapshot<WorkspaceState> retry;
        await using (var db = Context(connection))
        {
            await using var tx = await db.Database.BeginTransactionAsync(Token);
            retry = await Runner(methods)
                .SignalAsync(tx.GetDbTransaction(), first.Key, new RetryRelease(), Token);
            await tx.CommitAsync(Token);
        }

        Assert.Equal(released.State.ResourceId, retry.State.ResourceId);
        Assert.NotEqual(released.PendingCommandId, retry.PendingCommandId);
        Assert.Equal(retry, await Continue(connection, methods, released, false));
        Assert.Equal("compensated", (await Continue(connection, methods, retry, true)).State.Phase);
        Assert.Equal(1, methods.Invocations.Count(name => name == "retry"));
    }

    [Theory]
    [InlineData("tenant")]
    [InlineData("correlation")]
    [InlineData("causation")]
    [InlineData("alias")]
    [InlineData("schema")]
    [InlineData("resource")]
    public async Task Reply_WithAMismatchedEnvelopeValueOrResource_IsRejectedAndChangesNothing(
        string mismatch
    )
    {
        var connection = await Database();
        var methods = new WorkspaceMethods();
        var first = await Start(connection, methods, new(Guid.NewGuid()));
        var reply = Reply(first, true);
        var wrong = new IncomingMessage(
            reply.MessageId,
            reply.ProducerKey,
            mismatch == "alias" ? "unknown" : reply.MessageName,
            mismatch == "schema" ? 2 : 1,
            mismatch == "resource"
                ? JsonSerializer.SerializeToElement(
                    new ResourceReply(Guid.NewGuid(), true),
                    WorkspaceMethods.Json
                )
                : reply.Payload,
            mismatch == "tenant" ? "other" : null,
            mismatch == "correlation" ? Guid.NewGuid().ToString("D") : reply.CorrelationId,
            mismatch == "causation" ? Guid.NewGuid().ToString("D") : reply.CausationId
        );
        await using var db = Context(connection);
        await using var tx = await db.Database.BeginTransactionAsync(Token);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            Runner(methods).HandleReplyAsync(tx.GetDbTransaction(), first.Key, wrong, Token)
        );
        Assert.Equal(1, await Outgoing(db));
        Assert.Equal(first, await Read(db, Runner(methods), first.Key));
    }

    [Fact]
    public async Task Reply_MissingARequiredField_IsRejectedAndRecordsNoOutcomeOrRequest()
    {
        var connection = await Database();
        var methods = new WorkspaceMethods();
        var first = await Start(connection, methods, new(Guid.NewGuid()));
        var malformed = new IncomingMessage(
            Guid.NewGuid(),
            "resources",
            "resource.created",
            1,
            JsonSerializer.SerializeToElement(
                new { first.State.ResourceId },
                WorkspaceMethods.Json
            ),
            correlationId: first.Key.Id.ToString("D"),
            causationId: first.PendingCommandId!.Value.ToString("D")
        );
        await using (var db = Context(connection))
        {
            await using var tx = await db.Database.BeginTransactionAsync(Token);
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                Runner(methods).HandleReplyAsync(tx.GetDbTransaction(), first.Key, malformed, Token)
            );
            await tx.CommitAsync(Token);
        }

        await AssertStored(connection, methods, first.Key, first, 1);
    }

    // The outbox's budget is the default. The commit after the refusal would store a row that the
    // turn had written before the outbox refused its request.
    [Theory]
    [InlineData("start")]
    [InlineData("reply")]
    [InlineData("signal")]
    public async Task Turn_WhoseRequestIsOverTheOutboxBudget_IsRefusedAndChangesNothing(string turn)
    {
        var connection = await Database();
        var runner = Runner(Oversized(turn));
        var key = new WorkflowKey(Guid.NewGuid());
        WorkflowSnapshot<WorkspaceState>? before = null;
        await using (var db = Context(connection))
        {
            if (turn != "start")
            {
                await using var first = await db.Database.BeginTransactionAsync(Token);
                before = await runner.StartAsync(
                    first.GetDbTransaction(),
                    key,
                    new("workspace"),
                    Token
                );
                await first.CommitAsync(Token);
            }

            await using var tx = await db.Database.BeginTransactionAsync(Token);
            var transaction = tx.GetDbTransaction();
            await Assert.ThrowsAsync<JsonException>(() =>
                turn switch
                {
                    "start" => runner.StartAsync(transaction, key, new("workspace"), Token),
                    "reply" => runner.HandleReplyAsync(
                        transaction,
                        key,
                        Reply(before!, true),
                        Token
                    ),
                    _ => runner.SignalAsync(transaction, key, new RetryRelease(), Token),
                }
            );
            await tx.CommitAsync(Token);
        }

        await using var observer = Context(connection);
        Assert.Equal(before, await Read(observer, runner, key));
        Assert.Equal(turn == "start" ? 0 : 1, await Stored(observer));
        Assert.Equal(turn == "reply" ? 1 : 0, await Outgoing(observer));
    }

    [Fact]
    public async Task StoredWorkflow_ReadWithAnotherDefinitionVersion_IsRejected()
    {
        var connection = await Database();
        var methods = new WorkspaceMethods();
        var key = new WorkflowKey(Guid.NewGuid());
        await Start(connection, methods, key);
        await using var db = Context(connection);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            Read(db, Runner(methods, version: 2), key)
        );
    }

    // SqlClient would run each command of an ended transaction in autocommit, so the runner refuses
    // the transaction itself.
    [Fact]
    public async Task Turn_AfterItsTransactionEndedNatively_IsRejectedAndStoresNothing()
    {
        var connection = await Database();
        await using (var db = Context(connection))
        {
            await using var tx = await db.Database.BeginTransactionAsync(Token);
            await tx.GetDbTransaction().RollbackAsync(Token);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                Runner(CompletedAtStart())
                    .StartAsync(tx.GetDbTransaction(), new(Guid.NewGuid()), new("workspace"), Token)
            );
        }

        await using var observer = Context(connection);
        Assert.Equal(0, await Stored(observer));
    }

    // The caller's transaction is no part of an ambient one, so no turn and no read runs beside it.
    // The outbox would refuse it too, but only after the turn wrote its row, so the stored rows show
    // that the workflow refused.
    [Fact]
    public async Task WorkflowOperations_BesideAnAmbientTransaction_AreRejected()
    {
        var connection = await Database();
        var methods = new WorkspaceMethods();
        var first = await Start(connection, methods, new(Guid.NewGuid()));
        var paused = await Start(connection, methods, new(Guid.NewGuid()));
        foreach (bool success in new[] { true, false, false })
            paused = await Continue(connection, methods, paused, success);

        var runner = Runner(methods);
        await using (var db = Context(connection))
        {
            await using var owned = await db.Database.BeginTransactionAsync(Token);
            var tx = owned.GetDbTransaction();
            using (new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
                foreach (
                    var operation in new Func<Task>[]
                    {
                        () => runner.StartAsync(tx, new(Guid.NewGuid()), new("workspace"), Token),
                        () => runner.HandleReplyAsync(tx, first.Key, Reply(first, true), Token),
                        () => runner.SignalAsync(tx, paused.Key, new RetryRelease(), Token),
                        () => runner.ReadAsync(tx, first.Key, Token),
                    }
                )
                    await Assert.ThrowsAsync<InvalidOperationException>(operation);

            await owned.CommitAsync(Token);
        }

        await using var observer = Context(connection);
        Assert.Equal(first, await Read(observer, runner, first.Key));
        Assert.Equal(paused, await Read(observer, runner, paused.Key));
        Assert.Equal(2, await Stored(observer));
    }

    // A waiting workflow (status 1) has a pending command and a continuation; no change below keeps
    // the row consistent. The check constraints' text must hold on every database.
    [Theory]
    [InlineData("status = 2")]
    [InlineData("status = 3")]
    [InlineData("status = 9, pending_command_id = NULL")]
    [InlineData("pending_command_id = NULL")]
    [InlineData("continuation_name = NULL")]
    public async Task WorkflowRow_WithAContradictoryLifecycle_IsRefusedByTheTable(string change)
    {
        var connection = await Database();
        var methods = new WorkspaceMethods();
        var first = await Start(connection, methods, new(Guid.NewGuid()));
        string update = $"UPDATE {Provider.Table(Processes.Schema, Processes.Name)} SET {change}";
        await using (var db = Context(connection))
            await Assert.ThrowsAnyAsync<DbException>(() =>
                db.Database.ExecuteSqlRawAsync(update, Token)
            );

        await AssertStored(connection, methods, first.Key, first, 1);
    }

    // A second definition would otherwise be dropped, or replace the first, without a sign. Each
    // database's RegistrationTests has the same definition registered twice.
    [Fact]
    public void Workflow_RegisteredWithAnotherDefinitionForItsStartAndState_IsRejected()
    {
        var services = new ServiceCollection();
        Harness.AddWorkflow<WorkflowDatabase, SetupWorkspace, WorkspaceState>(
            services,
            new WorkspaceMethods().Define()
        );
        Assert.Throws<InvalidOperationException>(() =>
            Harness.AddWorkflow<WorkflowDatabase, SetupWorkspace, WorkspaceState>(
                services,
                new WorkspaceMethods().Define(type: "other")
            )
        );
    }

    // The named turn requests more than the budget, and the start brings the workflow to that turn.
    private static WorkflowDefinition<SetupWorkspace, WorkspaceState> Oversized(string turn)
    {
        var state = new WorkspaceState(Guid.NewGuid(), true, "pending");
        var large = new SetupWorkspace(new string('x', JsonAdmission.DefaultMaxBytes));
        return new WorkflowBuilder<SetupWorkspace, WorkspaceState>(
            "workspace",
            1,
            WorkspaceMethods.Json
        )
            .StartWith(
                new StartHandler<SetupWorkspace, WorkspaceState>(
                    (context, input) =>
                        turn == "signal"
                            ? WorkflowTurn.WaitForInput(state, "resume")
                            : Request(context, turn == "start" ? large : input)
                )
            )
            .OnReply<ResourceReply>(
                "answered",
                "resource.answered",
                1,
                new ReplyHandler<WorkspaceState, ResourceReply>(
                    (context, _, _) => Request(context, large)
                )
            )
            .OnSignal<RetryRelease>(
                "resume",
                new SignalHandler<WorkspaceState, RetryRelease>(
                    (context, _, _) => Request(context, large)
                )
            )
            .Build();

        WorkflowTurn<WorkspaceState> Request(WorkflowContext context, SetupWorkspace payload) =>
            WorkflowTurn.Request(state, Command(context, payload), "answered");
    }

    private static WorkflowDefinition<SetupWorkspace, WorkspaceState> CompletedAtStart() =>
        new WorkflowBuilder<SetupWorkspace, WorkspaceState>("workspace", 1, WorkspaceMethods.Json)
            .StartWith(
                new StartHandler<SetupWorkspace, WorkspaceState>(
                    (_, _) => WorkflowTurn.Complete(new WorkspaceState(Guid.NewGuid(), true, ""))
                )
            )
            .Build();
}
