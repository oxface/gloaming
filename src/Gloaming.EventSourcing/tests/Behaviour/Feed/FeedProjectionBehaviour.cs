using System.Data.Common;
using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.EventSourcing.FeedProof;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using static Gloaming.EventSourcing.FeedProof.FeedConsumer;

namespace Gloaming.EventSourcing.FeedBehaviour;

// Projection turns, activation and their recovery, through the EF runner and on the caller's
// transaction, as every database package promises them. Each database derives this class once.
public abstract class FeedProjectionBehaviour(FeedHarness harness)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly FeedLimits Limits = new(32, 1024 * 1024);

    [Fact]
    public async Task TwoReducers_OnRepeatedTurns_ApplyEventsOnceAndAChangedDefinitionIsRejected()
    {
        string connection = await harness.CreateAsync();
        await harness.LedgerAsync(connection, 1, 10);
        await harness.LedgerAsync(connection, 2, 5);
        await harness.ReviewAsync(connection, "Tenant", "same", 1);
        await using var services = harness.Services(connection);
        var runner = harness.Runner(services);
        Assert.Equal(ProjectionTurnStatus.Applied, (await LedgerTurnAsync(runner)).Status);
        Assert.Equal(
            ProjectionTurnStatus.Applied,
            (await runner.ProjectNextAsync(Reviews(), ReviewsProjection, Limits, Token)).Status
        );
        Assert.Equal(ProjectionTurnStatus.NoWork, (await LedgerTurnAsync(runner)).Status);
        Assert.Equal(
            ProjectionTurnStatus.NoWork,
            (await runner.ProjectNextAsync(Reviews(), ReviewsProjection, Limits, Token)).Status
        );
        await using var scope = services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<Views>();
        Assert.Equal(15, (await database.Set<LedgerView>().SingleAsync(Token)).Amount);
        Assert.Equal(1, (await database.Set<ReviewView>().SingleAsync(Token)).Amount);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            runner.ProjectNextAsync(Ledger(definition: "changed"), LedgerProjection, Limits, Token)
        );
    }

    [Theory]
    [InlineData("poison")]
    [InlineData("save")]
    [InlineData("constraint")]
    public async Task ReducerOrSaveFailure_InATurn_RollsTheTurnBackAndTheNextTurnApplies(
        string failure
    )
    {
        string connection = await harness.CreateAsync();
        await harness.LedgerAsync(connection, 1, 10);
        await using var services = harness.Services(connection);
        var runner = harness.Runner(services);
        var refusal = new InvalidOperationException("refused by the reducer");
        var bad = new Inline(
            async (database, generation, _, token) =>
            {
                database.Add(
                    new LedgerView
                    {
                        Generation = generation,
                        Id = StreamId,
                        Amount = 999,
                    }
                );
                if (failure == "poison")
                    throw refusal;

                if (failure == "save")
                {
                    // A callback may save in the turn's transaction; a later failure rolls it back.
                    await database.SaveChangesAsync(token);
                    throw refusal;
                }

                database.Add(
                    new LedgerView
                    {
                        Generation = generation,
                        Id = Guid.Empty,
                        Amount = -1,
                    }
                );
            }
        );
        if (failure == "constraint")
            await harness.SqlAsync(
                connection,
                harness.Database.AddCheckSql("app", "ledger_view", "positive", row =>
                    row + "amount >= 0"
                )
            );

        var thrown = await Assert.ThrowsAnyAsync<Exception>(() =>
            runner.ProjectNextAsync(Ledger(), bad, Limits, Token)
        );
        if (failure == "constraint")
            Assert.True(
                harness.Database.IsCheckViolation(
                    Assert.IsAssignableFrom<DbException>(
                        Assert.IsType<DbUpdateException>(thrown).InnerException
                    )
                )
            );
        else
            Assert.Same(refusal, thrown);

        Assert.Equal(0, await harness.CountAsync(connection, harness.Table("ledger_view")));
        Assert.Equal(
            0,
            await harness.CountAsync(connection, harness.FeedTable("projection_checkpoints"))
        );
        Assert.Equal(ProjectionTurnStatus.Applied, (await LedgerTurnAsync(runner)).Status);
    }

    // Ending the transaction is an unsupported callback escape, detected but never undone: a
    // commit persists what the turn wrote before it. Committing through EF clears the context's
    // current transaction. Ending the native transaction leaves EF's wrapper current; closing the
    // connection fails the connection identity check.
    [Theory]
    [InlineData("ef-commit")]
    [InlineData("commit")]
    [InlineData("rollback")]
    [InlineData("dispose")]
    [InlineData("close")]
    public async Task Turn_WhenItsReducerEndsTheTransactionOrClosesTheConnection_IsRejected(
        string ending
    )
    {
        string connection = await harness.CreateAsync();
        await harness.LedgerAsync(connection, 1, 10);
        var saves = new SaveCount();
        await using var services = harness.Services(connection, saves);
        var runner = harness.Runner(services);
        var bad = new Inline(
            async (database, generation, _, token) =>
            {
                database.Add(
                    new LedgerView
                    {
                        Generation = generation,
                        Id = StreamId,
                        Amount = 999,
                    }
                );
                var native = database.Database.CurrentTransaction!.GetDbTransaction();
                if (ending == "ef-commit")
                    await database.Database.CurrentTransaction!.CommitAsync(token);
                else if (ending == "commit")
                    await native.CommitAsync(token);
                else if (ending == "rollback")
                    await native.RollbackAsync(token);
                else if (ending == "dispose")
                    await native.DisposeAsync();
                else
                    await database.Database.GetDbConnection().CloseAsync();
            }
        );

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            runner.ProjectNextAsync(Ledger(), bad, Limits, Token)
        );

        // The runner refused before the save. A later step refuses too, with the same type.
        Assert.Equal(0, saves.Started);
        Assert.Equal(0, await harness.CountAsync(connection, harness.Table("ledger_view")));
        // A commit persists the starting checkpoint row the turn inserted before the callback.
        Assert.Equal(
            ending.EndsWith("commit", StringComparison.Ordinal) ? 1 : 0,
            await harness.CountAsync(connection, harness.FeedTable("projection_checkpoints"))
        );
        Assert.Equal(ProjectionTurnStatus.Applied, (await LedgerTurnAsync(runner)).Status);
    }

    [Fact]
    public async Task TurnOrActivation_WhenCancelled_ThrowsAndLeavesTheEventsForTheNextTurn()
    {
        string connection = await harness.CreateAsync();
        await harness.LedgerAsync(connection, 1, 10);
        await using var services = harness.Services(connection);
        var runner = harness.Runner(services);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var holding = new Inline(
            async (database, generation, _, token) =>
            {
                database.Add(
                    new LedgerView
                    {
                        Generation = generation,
                        Id = StreamId,
                        Amount = 999,
                    }
                );
                entered.SetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
        );
        var first = runner.ProjectNextAsync(Ledger(), holding, Limits, cancellation.Token);
        await entered.Task.WaitAsync(Token);
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            runner.ActivateAsync("ledger", "v1", null, cancellation.Token)
        );
        Assert.Equal(ProjectionTurnStatus.Applied, (await LedgerTurnAsync(runner)).Status);
        await using var scope = services.CreateAsyncScope();
        Assert.Equal(
            10,
            (
                await scope
                    .ServiceProvider.GetRequiredService<Views>()
                    .Set<LedgerView>()
                    .SingleAsync(Token)
            ).Amount
        );
    }

    // Cancelled after the reducer returned, a turn either stops with nothing committed or, once
    // its commit has begun, finishes it: the caller always knows which.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Turn_CancelledAfterItsReducer_StopsBeforeTheCommitOrFinishesIt(
        bool committing
    )
    {
        string connection = await harness.CreateAsync();
        await harness.LedgerAsync(connection, 1, 10);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        await using (
            var cancelling = harness.Services(
                connection,
                new CancelAfterReducer(cancellation, committing)
            )
        )
        {
            var turn = harness
                .Runner(cancelling)
                .ProjectNextAsync(Ledger(), LedgerProjection, Limits, cancellation.Token);
            if (committing)
                Assert.Equal(ProjectionTurnStatus.Applied, (await turn).Status);
            else
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => turn);
        }

        Assert.True(cancellation.IsCancellationRequested);
        Assert.Equal(
            committing ? 1 : 0,
            await harness.CountAsync(connection, harness.Table("ledger_view"))
        );
        await using var services = harness.Services(connection);
        Assert.Equal(
            committing ? ProjectionTurnStatus.NoWork : ProjectionTurnStatus.Applied,
            (await LedgerTurnAsync(harness.Runner(services))).Status
        );
    }

    [Fact]
    public async Task NewGeneration_DuringLiveAppends_IsActivatedOnlyWhenCaughtUpAndThePointerIsAsExpected()
    {
        string connection = await harness.CreateAsync();
        await harness.LedgerAsync(connection, 1, 10);
        await using var services = harness.Services(connection);
        var runner = harness.Runner(services);
        await LedgerTurnAsync(runner);
        Assert.Equal(ActivationStatus.Activated, await ActivateAsync(runner, "v1", null));
        await harness.LedgerAsync(connection, 2, 5);
        Assert.Equal(ActivationStatus.AlreadyActive, await ActivateAsync(runner, "v1", null));
        await LedgerTurnAsync(runner, "v2", new(1, 1024 * 1024));
        Assert.Equal(ActivationStatus.NotCaughtUp, await ActivateAsync(runner, "v2", "v1"));
        await LedgerTurnAsync(runner, "v2");
        await harness.LedgerAsync(connection, 3, 7);
        Assert.Equal(ActivationStatus.NotCaughtUp, await ActivateAsync(runner, "v2", "v1"));
        await LedgerTurnAsync(runner, "v2");
        Assert.Equal(ActivationStatus.Conflict, await ActivateAsync(runner, "v2", null));
        Assert.Equal(ActivationStatus.Activated, await ActivateAsync(runner, "v2", "v1"));
        Assert.Equal(ActivationStatus.AlreadyActive, await ActivateAsync(runner, "v2", "v1"));
        // The retired generation still projects; the pointer, not the amount, names the winner.
        await LedgerTurnAsync(runner);
        Assert.Equal("v2:22", await ActiveLedgerAsync(connection));
    }

    // A generation abandoned after a partial backfill keeps its rows under its own name; a fresh
    // generation backfills from Start, and a reader that joins the active pointer sees only it.
    [Fact]
    public async Task ActiveGeneration_AfterAnAbandonedPartialBackfill_HoldsOnlyItsOwnTotal()
    {
        string connection = await harness.CreateAsync();
        await harness.LedgerAsync(connection, 1, 10);
        await harness.LedgerAsync(connection, 2, 5);
        await harness.LedgerAsync(connection, 3, 7);
        await using var services = harness.Services(connection);
        var runner = harness.Runner(services);
        Assert.Equal(
            ProjectionTurnStatus.Applied,
            (await LedgerTurnAsync(runner, "abandoned", new(1, 1024 * 1024))).Status
        );
        ProjectionTurnStatus status;
        do status = (await LedgerTurnAsync(runner, "next", new(1, 1024 * 1024))).Status;
        while (status == ProjectionTurnStatus.Applied);

        Assert.Equal(ProjectionTurnStatus.NoWork, status);
        Assert.Equal(ActivationStatus.Activated, await ActivateAsync(runner, "next", null));
        Assert.Equal("next:22", await ActiveLedgerAsync(connection));
        Assert.Equal(
            10L,
            Convert.ToInt64(
                await harness.ScalarAsync(
                    connection,
                    $"SELECT amount FROM {harness.Table("ledger_view")} WHERE generation = 'abandoned'"
                ),
                System.Globalization.CultureInfo.InvariantCulture
            )
        );
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TurnCommit_WhenUnconfirmed_IsInspectedAsCommittedOrNotBeforeResuming(
        bool committed
    )
    {
        string connection = await harness.CreateAsync();
        await harness.LedgerAsync(connection, 1, 10);
        string observer = await harness.ObserverAsync(connection);
        await using var fresh = harness.Services(connection);
        var runner = harness.Runner(fresh);
        var first = await harness.ReadAsync(connection, harness.Start, Limits);
        Assert.Single(first.Events);

        int reducerCalls = 0;
        var candidate = Ledger("v2", "ledger-inspection-v2");
        var counting = new Inline(
            (database, generation, page, _) =>
            {
                reducerCalls++;
                database.Add(
                    new LedgerView
                    {
                        Generation = generation,
                        Id = StreamId,
                        Amount = page
                            .Events.Single()
                            .Envelope.GetProperty("payload")
                            .GetProperty("amount")
                            .GetInt32(),
                    }
                );
                return Task.CompletedTask;
            }
        );
        Assert.Equal(
            (null, null, null),
            await harness.ObserveAsync(observer, candidate.Name, candidate.Generation, Token)
        );
        Assert.Equal(ProjectionTurnStatus.Applied, (await LedgerTurnAsync(runner)).Status);
        Assert.Equal(ActivationStatus.Activated, await ActivateAsync(runner, "v1", null));
        Assert.Equal(
            (null, null, null),
            await harness.ObserveAsync(observer, "Ledger", "v1", Token)
        );
        Assert.Equal(
            ("v1", null, null),
            await harness.ObserveAsync(observer, candidate.Name, candidate.Generation, Token)
        );

        await using (var services = harness.Services(connection, new CommitFault(committed)))
        {
            var uncertain = await Assert.ThrowsAsync<CommitNotConfirmedException>(() =>
                harness.Runner(services).ProjectNextAsync(candidate, counting, Limits, Token)
            );
            Assert.IsType<IOException>(uncertain.InnerException);
            Assert.Equal(
                (null, candidate.Name, candidate.Generation),
                (uncertain.StreamId, uncertain.ProjectionName, uncertain.Generation)
            );
        }

        Assert.Equal(1, reducerCalls);
        var observed = await harness.ObserveAsync(
            observer,
            candidate.Name,
            candidate.Generation,
            Token
        );
        Assert.Equal(
            ("v1", committed ? candidate.DefinitionId : null, committed ? first.Next.Value : null),
            observed
        );
        var output = await CandidateOutputAsync();
        if (committed)
            Assert.Equal(10, Assert.Single(output));
        else
            Assert.Empty(output);

        Assert.Equal(
            observed,
            await harness.ObserveAsync(observer, candidate.Name, candidate.Generation, Token)
        );
        Assert.Equal(1, reducerCalls);

        // Resuming is a separate mutating decision, not part of observation.
        Assert.Equal(
            committed ? ProjectionTurnStatus.NoWork : ProjectionTurnStatus.Applied,
            (await runner.ProjectNextAsync(candidate, counting, Limits, Token)).Status
        );
        Assert.Equal(committed ? 1 : 2, reducerCalls);
        Assert.Equal(10, Assert.Single(await CandidateOutputAsync()));

        async Task<int[]> CandidateOutputAsync()
        {
            await using var scope = fresh.CreateAsyncScope();
            return await scope
                .ServiceProvider.GetRequiredService<Views>()
                .Set<LedgerView>()
                .Where(x => x.Generation == candidate.Generation)
                .Select(x => x.Amount)
                .ToArrayAsync(Token);
        }
    }

    [Fact]
    public async Task CheckpointAdvance_RefusedByTheDatabase_RollsBackTheOutputAndCanBeRerun()
    {
        string connection = await harness.CreateAsync();
        await harness.LedgerAsync(connection, 1, 10);
        string start = harness.Start.Value;
        // The first turn's checkpoint insert passes; its advance fails.
        await harness.SqlAsync(
            connection,
            harness.Database.AddCheckSql(
                harness.Location.Schema,
                "projection_checkpoints",
                "start_only",
                row => $"{row}cursor = '{start}'"
            )
        );
        await using var services = harness.Services(connection);
        var failure = await Assert.ThrowsAnyAsync<DbException>(() =>
            LedgerTurnAsync(harness.Runner(services))
        );
        Assert.True(harness.Database.IsCheckViolation(failure));
        Assert.Equal(0, await harness.CountAsync(connection, harness.Table("ledger_view")));

        await harness.SqlAsync(
            connection,
            harness.Database.DropCheckSql(
                harness.Location.Schema,
                "projection_checkpoints",
                "start_only"
            )
        );
        Assert.Equal(
            ProjectionTurnStatus.Applied,
            (await LedgerTurnAsync(harness.Runner(services))).Status
        );
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CleanupFailure_AfterAnAppliedOrFailedTurn_KeepsThatOutcomeAndDisposesTheContext(
        bool apply
    )
    {
        string connection = await harness.CreateAsync();
        await harness.LedgerAsync(connection, 1, 10);
        await using var services = harness.Services(connection);
        var runner = new ProjectionRunner<Views>(
            new CleanupScopes(services.GetRequiredService<IServiceScopeFactory>()),
            harness.Feed
        );
        Views? captured = null;
        var poison = new InvalidOperationException("owned poison reader");
        var reducer = new Inline(
            (database, generation, _, _) =>
            {
                captured = database;
                if (!apply)
                    throw poison;

                database.Add(
                    new LedgerView
                    {
                        Generation = generation,
                        Id = StreamId,
                        Amount = 10,
                    }
                );
                return Task.CompletedTask;
            }
        );
        if (apply)
        {
            var result = await runner.ProjectNextAsync(Ledger(), reducer, Limits, Token);
            Assert.Equal(ProjectionTurnStatus.Applied, result.Status);
            Assert.IsType<IOException>(result.CleanupFailure);
            // An idle turn commits nothing, so its cleanup failure is the turn's failure.
            await Assert.ThrowsAsync<IOException>(() =>
                runner.ProjectNextAsync(Ledger(), reducer, Limits, Token)
            );
        }
        else
            Assert.Same(
                poison,
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    runner.ProjectNextAsync(Ledger(), reducer, Limits, Token)
                )
            );

        Assert.NotNull(captured);
        Assert.Throws<ObjectDisposedException>(() => captured.ChangeTracker.Entries().ToArray());
        Assert.Equal(
            apply ? ProjectionTurnStatus.NoWork : ProjectionTurnStatus.Applied,
            (await LedgerTurnAsync(harness.Runner(services))).Status
        );
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ActivationCommit_WhenUnconfirmed_IsInspectedWhileAnAppendIsStillOpen(
        bool committed
    )
    {
        string connection = await harness.CreateAsync();
        await harness.LedgerAsync(connection, 1, 10);
        string observer = await harness.ObserverAsync(connection);
        await using var services = harness.Services(connection);
        var runner = harness.Runner(services);
        var candidate = Ledger("v2", "ledger-inspection-v2");
        Assert.Equal(ProjectionTurnStatus.Applied, (await LedgerTurnAsync(runner)).Status);
        var projected = await runner.ProjectNextAsync(candidate, LedgerProjection, Limits, Token);
        Assert.Equal(ProjectionTurnStatus.Applied, projected.Status);
        string cursor = Assert.IsType<FeedPage>(projected.Page).Next.Value;
        Assert.Equal(ActivationStatus.Activated, await ActivateAsync(runner, "v1", null));

        await using (var failing = harness.Services(connection, new CommitFault(committed)))
        {
            var uncertain = await Assert.ThrowsAsync<CommitNotConfirmedException>(() =>
                harness
                    .Runner(failing)
                    .ActivateAsync(candidate.Name, candidate.Generation, "v1", Token)
            );
            Assert.IsType<IOException>(uncertain.InnerException);
            Assert.Equal(
                (null, candidate.Name, candidate.Generation),
                (uncertain.StreamId, uncertain.ProjectionName, uncertain.Generation)
            );
        }

        await using var writer = await harness.OpenAsync(connection);
        await using var transaction = await writer.BeginTransactionAsync(Token);
        await harness.LedgerAsync(transaction, 2, 5);
        // The insert holds the feed head; inspect before ending this transaction.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        var observed = await harness.ObserveAsync(
            observer,
            candidate.Name,
            candidate.Generation,
            deadline.Token
        );
        deadline.Token.ThrowIfCancellationRequested();
        Assert.Equal((committed ? "v2" : "v1", candidate.DefinitionId, cursor), observed);
        if (committed)
            await transaction.CommitAsync(Token);
        else
            await transaction.RollbackAsync(Token);

        Assert.Equal(
            observed,
            await harness.ObserveAsync(observer, candidate.Name, candidate.Generation, Token)
        );

        // A cutover retry is separate from inspection, even when it reports AlreadyActive.
        Assert.Equal(
            committed ? ActivationStatus.AlreadyActive : ActivationStatus.Activated,
            await ActivateAsync(runner, candidate.Generation, "v1")
        );
        if (committed)
        {
            Assert.Equal(
                ProjectionTurnStatus.Applied,
                (await LedgerTurnAsync(runner, "v3")).Status
            );
            Assert.Equal(ActivationStatus.Activated, await ActivateAsync(runner, "v3", "v2"));
            // v3 supersedes the observed v2 cutover; it does not tell us that v2 failed.
            Assert.Equal(
                ("v3", candidate.DefinitionId, cursor),
                await harness.ObserveAsync(observer, candidate.Name, candidate.Generation, Token)
            );
        }
    }

    // An idle turn has nothing to retain: it writes nothing and attempts no commit. The first
    // turn creates the checkpoint even when the feed holds no events.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IdleTurn_WithOrWithoutEarlierEvents_ReturnsNoWorkWithoutCommitting(bool facts)
    {
        string connection = await harness.CreateAsync();
        if (facts)
            await harness.LedgerAsync(connection, 1, 10);

        await using var services = harness.Services(connection);
        var first = await LedgerTurnAsync(harness.Runner(services));
        Assert.Equal(ProjectionTurnStatus.Applied, first.Status);
        Assert.Equal(facts ? 1 : 0, first.Page!.Events.Count);
        Assert.Equal(
            ProjectionTurnStatus.NoWork,
            (await LedgerTurnAsync(harness.Runner(services))).Status
        );

        await using (var faulted = harness.Services(connection, new CommitFault(false)))
        {
            var idle = await LedgerTurnAsync(harness.Runner(faulted));
            Assert.Null(idle.CleanupFailure);
            Assert.Equal(ProjectionTurnStatus.NoWork, idle.Status);
        }

        await harness.LedgerAsync(connection, facts ? 2 : 1, 5);
        Assert.Equal(
            ProjectionTurnStatus.Applied,
            (await LedgerTurnAsync(harness.Runner(services))).Status
        );
    }

    [Theory]
    [InlineData("suppress")]
    [InlineData("detach")]
    public async Task Turn_WhenItsSaveLeavesWritesUnsavedOrDetached_IsRejectedWithoutAdvancing(
        string omission
    )
    {
        string connection = await harness.CreateAsync();
        await harness.LedgerAsync(connection, 1, 10);
        await using (
            var suppressed = harness.Services(connection, new SuppressProjectionSave(omission))
        )
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                LedgerTurnAsync(harness.Runner(suppressed))
            );
        }

        await using var fresh = harness.Services(connection);
        Assert.Equal(
            ProjectionTurnStatus.Applied,
            (await LedgerTurnAsync(harness.Runner(fresh))).Status
        );
        await using var scope = fresh.CreateAsyncScope();
        Assert.Equal(
            10,
            (
                await scope
                    .ServiceProvider.GetRequiredService<Views>()
                    .Set<LedgerView>()
                    .SingleAsync(Token)
            ).Amount
        );
    }

    [Fact]
    public async Task ProjectionDeletion_SavedOrSuppressed_AdvancesTheCheckpointOnlyWhenSaved()
    {
        string connection = await harness.CreateAsync();
        await harness.LedgerAsync(connection, 1, 10);
        await using var services = harness.Services(connection);
        await LedgerTurnAsync(harness.Runner(services));
        await harness.LedgerAsync(connection, 2, 5);
        var remove = new Inline(
            async (db, _, _, ct) => db.Remove(await db.Set<LedgerView>().SingleAsync(ct))
        );
        // A suppressed save leaves the deletion pending, so it cannot advance the checkpoint.
        await using (
            var suppressed = harness.Services(connection, new SuppressProjectionSave("suppress"))
        )
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                harness.Runner(suppressed).ProjectNextAsync(Ledger(), remove, Limits, Token)
            );

        var runner = harness.Runner(services);
        Assert.Equal(
            ProjectionTurnStatus.Applied,
            (await runner.ProjectNextAsync(Ledger(), remove, Limits, Token)).Status
        );
        Assert.Equal(
            ProjectionTurnStatus.NoWork,
            (await runner.ProjectNextAsync(Ledger(), remove, Limits, Token)).Status
        );
        Assert.Equal(0, await harness.CountAsync(connection, harness.Table("ledger_view")));
    }

    // Without EF, a turn and an activation run on the caller's transaction: the reducer writes on
    // it, and only the caller's commit keeps the output, the checkpoint and the pointer.
    [Fact]
    public async Task TurnAndActivation_WithoutTheRunner_RollBackWithTheCallerTransaction()
    {
        string connection = await harness.CreateAsync();
        await harness.LedgerAsync(connection, 1, 10);
        var counting = new SqlLedger(harness);

        Assert.Equal(ProjectionTurnStatus.Applied, await TurnAsync(commit: false));
        Assert.Equal(0, await harness.CountAsync(connection, harness.Table("ledger_view")));
        Assert.Equal(
            0,
            await harness.CountAsync(connection, harness.FeedTable("projection_checkpoints"))
        );
        Assert.Equal(ProjectionTurnStatus.Applied, await TurnAsync(commit: true));
        Assert.Equal(ProjectionTurnStatus.NoWork, await TurnAsync(commit: true));
        Assert.Equal(1, await harness.CountAsync(connection, harness.Table("ledger_view")));

        await using (var session = await harness.OpenAsync(connection))
        await using (var transaction = await session.BeginTransactionAsync(Token))
        {
            var result = await harness.Feed.ActivateAsync(transaction, "ledger", "v1", null, Token);
            Assert.Equal(ActivationStatus.Activated, result.Status);
            await transaction.RollbackAsync(Token);
        }

        Assert.Equal(
            0,
            await harness.CountAsync(connection, harness.FeedTable("projection_active"))
        );

        async Task<ProjectionTurnStatus> TurnAsync(bool commit)
        {
            await using var session = await harness.OpenAsync(connection);
            await using var transaction = await session.BeginTransactionAsync(
                System.Data.IsolationLevel.ReadCommitted,
                Token
            );
            var result = await harness.Feed.ProjectNextAsync(
                transaction,
                Ledger(),
                counting,
                Limits,
                Token
            );
            if (commit)
                await transaction.CommitAsync(Token);
            else
                await transaction.RollbackAsync(Token);

            return result.Status;
        }
    }

    // Microsoft.Data.Sqlite refuses a statement whose token is cancelled with a cancellation that
    // doesn't carry the token, and a reducer can end with a token of its own.
    [Theory]
    [InlineData("refused statement")]
    [InlineData("another token")]
    public async Task Turn_WhoseReducerIsCancelledWithoutTheRunner_ThrowsTheCallersCancellation(
        string shape
    )
    {
        string connection = await harness.CreateAsync();
        await harness.LedgerAsync(connection, 1, 10);
        await using var session = await harness.OpenAsync(connection);
        await using var transaction = await session.BeginTransactionAsync(
            System.Data.IsolationLevel.ReadCommitted,
            Token
        );
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var failure = new TaskCanceledException(
            "The reducer stopped.",
            null,
            new CancellationToken(canceled: true)
        );
        var reducer = new CancellingReducer(
            caller,
            shape == "another token" ? new ThrowingReducer(failure) : new SqlLedger(harness)
        );

        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            harness.Feed.ProjectNextAsync(transaction, Ledger(), reducer, Limits, caller.Token)
        );

        Assert.Equal(caller.Token, cancelled.CancellationToken);
        if (shape == "another token")
            Assert.Same(failure, cancelled.InnerException);
    }

    // Cancels the caller once the turn has reached its reducer, and then runs that reducer.
    private sealed class CancellingReducer(CancellationTokenSource caller, IProjection reducer)
        : IProjection
    {
        public async Task ApplyAsync(
            DbTransaction transaction,
            string generation,
            FeedPage page,
            CancellationToken cancellationToken
        )
        {
            await caller.CancelAsync();
            await reducer.ApplyAsync(transaction, generation, page, cancellationToken);
        }
    }

    private sealed class ThrowingReducer(Exception failure) : IProjection
    {
        public Task ApplyAsync(
            DbTransaction transaction,
            string generation,
            FeedPage page,
            CancellationToken cancellationToken
        ) => Task.FromException(failure);
    }

    // A Dapper-style reducer: one row per page's ledger event count, written with SQL on the
    // turn's transaction.
    private sealed class SqlLedger(FeedHarness harness) : IProjection
    {
        public async Task ApplyAsync(
            DbTransaction transaction,
            string generation,
            FeedPage page,
            CancellationToken cancellationToken
        )
        {
            await using var command = transaction.Connection!.CreateCommand();
            command.Transaction = transaction;
            command.CommandText =
                $"INSERT INTO {harness.Table("ledger_view")}(generation, id, amount) VALUES(@generation, @id, @amount)";
            FeedHarness.Parameter(command, "generation", generation);
            FeedHarness.Parameter(command, "id", harness.Uuid(StreamId));
            FeedHarness.Parameter(command, "amount", page.Events.Count);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private static Task<ProjectionTurnResult> LedgerTurnAsync(
        ProjectionRunner<Views> runner,
        string generation = "v1",
        FeedLimits? limits = null
    ) => runner.ProjectNextAsync(Ledger(generation), LedgerProjection, limits ?? Limits, Token);

    private static async Task<ActivationStatus> ActivateAsync(
        ProjectionRunner<Views> runner,
        string generation,
        string? expected
    ) => (await runner.ActivateAsync("ledger", generation, expected, Token)).Status;

    // Reads the active ledger generation and its amount in one statement.
    private async Task<string> ActiveLedgerAsync(string connection)
    {
        await using var session = await harness.OpenAsync(connection);
        await using var query = session.CreateCommand();
        query.CommandText =
            $"SELECT v.generation, v.amount FROM {harness.Table("ledger_view")} v JOIN {harness.FeedTable("projection_active")} a ON a.name = 'ledger' AND a.generation = v.generation";
        await using var reader = await query.ExecuteReaderAsync(Token);
        Assert.True(await reader.ReadAsync(Token));
        string active = reader.GetString(0) + ":" + reader.GetInt32(1);
        Assert.False(await reader.ReadAsync(Token));
        return active;
    }

    private sealed class CleanupScopes(IServiceScopeFactory inner) : IServiceScopeFactory
    {
        public IServiceScope CreateScope() => new CleanupScope(inner.CreateScope());

        private sealed class CleanupScope(IServiceScope scope) : IServiceScope, IAsyncDisposable
        {
            public IServiceProvider ServiceProvider => scope.ServiceProvider;

            public void Dispose()
            {
                scope.Dispose();
                throw new IOException("owned scope cleanup failure");
            }

            public async ValueTask DisposeAsync()
            {
                if (scope is IAsyncDisposable asynchronous)
                    await asynchronous.DisposeAsync();
                else
                    scope.Dispose();

                throw new IOException("owned scope cleanup failure");
            }
        }
    }

    public sealed class CommitFault(bool accepted) : DbTransactionInterceptor
    {
        public override ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction,
            TransactionEventData eventData,
            InterceptionResult result,
            CancellationToken cancellationToken = default
        ) =>
            accepted
                ? ValueTask.FromResult(result)
                : ValueTask.FromException<InterceptionResult>(
                    new IOException("Commit acknowledgment unavailable before provider call.")
                );

        public override Task TransactionCommittedAsync(
            DbTransaction transaction,
            TransactionEndEventData eventData,
            CancellationToken cancellationToken = default
        ) =>
            Task.FromException(
                new IOException("Commit acknowledgment lost after provider completion.")
            );
    }

    // Cancels the caller's token once the turn's save has returned, or once its commit has begun.
    private sealed class CancelAfterReducer(CancellationTokenSource cancellation, bool committing)
        : DbTransactionInterceptor,
            ISaveChangesInterceptor
    {
        public async ValueTask<int> SavedChangesAsync(
            SaveChangesCompletedEventData eventData,
            int result,
            CancellationToken cancellationToken = default
        )
        {
            if (!committing)
                await cancellation.CancelAsync();

            return result;
        }

        public override async ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction,
            TransactionEventData eventData,
            InterceptionResult result,
            CancellationToken cancellationToken = default
        )
        {
            if (committing)
                await cancellation.CancelAsync();

            return result;
        }
    }

    private sealed class SaveCount : SaveChangesInterceptor
    {
        public int Started { get; private set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            Started++;
            return ValueTask.FromResult(result);
        }
    }

    // The turn trusts the context's save. It refuses only one that returns with the staged writes
    // still pending or detached; an interceptor that accepts changes or rolls a savepoint back is
    // the consumer's own code and is not detected.
    private sealed class SuppressProjectionSave(string omission) : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            if (omission == "suppress")
                return ValueTask.FromResult(InterceptionResult<int>.SuppressWithResult(0));

            foreach (var entry in eventData.Context!.ChangeTracker.Entries().ToArray())
                entry.State = EntityState.Detached;
            return ValueTask.FromResult(result);
        }
    }
}
