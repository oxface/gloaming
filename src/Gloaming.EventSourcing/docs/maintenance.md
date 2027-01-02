# Rebuild, regenerate and project

Three operations of
[Gloaming.EventSourcing.EntityFrameworkCore](../Gloaming.EventSourcing.EntityFrameworkCore/README.md) that you call
yourself. An ordinary load, append or read never starts one of them.

| You want to | Use | Scope, transaction and commit |
| --- | --- | --- |
| Compute the inline state of one stream again from its events, in your own transaction | [`AggregateRebuilder`](#rebuild-one-stream) | Yours |
| Do the same as one complete operation, with a retry after a lost race | [`AggregateRegenerator`](#regenerate-one-stream) | Its own |
| Apply the next page of a committed feed to a projection, or activate a generation | [`ProjectionRunner`](#run-a-projection) | Its own |

The library has no worker, schedule or progress report for them: your host decides when to call, for which streams,
how often to repeat and what to log.

## Rebuild one stream

A rebuild replaces the inline state of one stream with the state that its events give. It repairs a state row that is
missing, behind its header, recorded at another time or unreadable, because it doesn't decode the old body. Use it too
after you
[change the inline state or `Evolve`](../Gloaming.EventSourcing.EntityFrameworkCore/README.md#changing-the-inline-state-or-evolve).

Derive `AggregateRebuilder<TAggregate, TEvent, TStreamRecord, TInlineStateRecord>` and register it with
`AddAggregateRebuilder<TAggregate, TRebuilder>()`. It needs no event store:

```csharp
public sealed class LedgerRebuilder(LedgerDatabase database, IEventHistoryReader<Movement, LedgerStream> history)
    : AggregateRebuilder<Ledger, Movement, LedgerStream, BalanceRow>(
        database, "ledger", new LedgerStateMapping(), history)
{
    protected override Ledger Rehydrate(LedgerStream stream, IReadOnlyList<Movement> events) =>
        new(stream.Id, stream.Version, Ledger.Fold(events));
}

// In the operation, with the injected IAggregateRebuilder<Ledger>:
await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
var result = await rebuilder.RebuildAsync(id, cancellationToken); // Null: no such stream.
await transaction.CommitAsync(cancellationToken);
```

`Rehydrate` replays events that already happened. Make it deterministic, without outside effects, without pending
events and without the rules that a command checks today.

- **You commit.** `RebuildAsync` saves its repair in your open transaction and calls no commit. Without one it throws
  `InvalidOperationException` ("A rebuild requires the caller's open transaction.").
- **The context tracks nothing.** The rebuild's save writes everything that the context tracks, so a context with
  tracked entities is refused ("Rebuild in a context that tracks no entities.").
- **It changes no event.** The stream's version and its recorded times stay; its header gets a new concurrency stamp.
- **It checks the history,** also when your own `IEventHistoryReader` read it: every version from 1 to the header's,
  in order, with recorded times in UTC that don't go back and that fit the header. `EventHistoryException` reports a
  gap, a missing or extra version or a time that goes back; `InvalidDataException` reports the rest.
- **State ahead of its header is not repaired.** It throws `InvalidDataException`.
- **After a success** the rebuild stops tracking both rows, so the same context can rebuild another stream in the same
  transaction. **After a failure** they can stay tracked: roll back, discard the context and start again.

The whole history is in memory during a rebuild. A rebuild doesn't undo a decision that a command already made from
wrong state.

### Rebuilds and writers

Gloaming takes no lock before a rebuild reads. Each append and each rebuild gives the header a new stamp, so when two
operations loaded the same header, the one that saves second fails at its save: an append that decided from the state
before the repair, a rebuild that read before an append, or one of two rebuilds.
[`EventStreamConflicts`](../Gloaming.EventSourcing.EntityFrameworkCore/README.md#classifying-a-lost-race) recognizes
that failure. A command that committed before the rebuild read the stream is not affected.

- **SQL Server with `READ_COMMITTED_SNAPSHOT` off,** its default: a load that starts after another writer saved waits
  for that writer's transaction on the stream and reads what it committed, so it doesn't lose. SQL Server can also end
  one of two interleaved operations as a deadlock victim (error 1205).
- **SQLite** has one writer at a time. `BeginTransactionAsync` waits for an open one and can fail with `SQLITE_BUSY`
  before anything is read; from then on every other writer waits for your commit. A transaction that asks for read
  committed is serializable.

If a rebuild must not compete, stop the writers yourself.

## Regenerate one stream

`AggregateRegenerator<TAggregate, TContext>` runs a rebuild as one complete operation. Each attempt creates a scope
from your `IServiceScopeFactory`, resolves the context and the rebuilder, begins a `ReadCommitted` transaction
(serializable on SQLite), rebuilds and commits:

```csharp
var regenerator = new AggregateRegenerator<Ledger, LedgerDatabase>(scopes);
var result = await regenerator.RegenerateAsync(
    id,
    new AggregateRegenerationOptions { MaxAttempts = 3, RetryDelay = TimeSpan.FromMilliseconds(100) },
    cancellationToken);
```

The defaults are one attempt and no delay. The rebuilder must use the `TContext` of its scope, because the regenerator
commits only that context's transaction.

**The scope factory gives a fresh context.** The context tracks nothing, has no transaction and its connection is
closed; otherwise, and inside an ambient transaction, the call throws `InvalidOperationException`. So neither a
regeneration nor a projection works on an in-memory SQLite database that lives on one open connection, as `:memory:`
does; use a file. When the context needs a tenant or another operation context, pass a factory that establishes it
before it returns the scope, and that disposes the scope when this fails. For a tenant of `Gloaming.Tenancy`,
[`ForTenantContext`](../../Gloaming.Tenancy/Gloaming.Tenancy/README.md#scopes-that-another-operation-creates) makes one,
as in
[stock-position maintenance](../../../samples/Wholesale/modules/Inventory/Inventory/StockPositions/StockPositionMaintenance.cs),
whose caller has already authorized the tenant. `MaxAttempts` does not repeat such a failure.

| Status | Meaning |
| --- | --- |
| `Completed` | The commit was acknowledged. `CapturedHead` has the version and time of the rebuilt stream. |
| `NotFound` | The context sees no such stream. Nothing was written. |
| `Conflict` | Every attempt lost a race. Nothing was written. |

Every other ending is thrown, after the attempt's transaction and scope are disposed:

| Exception | Meaning |
| --- | --- |
| `OperationCanceledException` | You cancelled before the commit began, or before an attempt that commits nothing had ended. The attempt's work is discarded. |
| `CommitNotConfirmedException` | The commit began and was not acknowledged, so **the repair can be stored**. `StreamId` names the stream, and the inner exception is what the commit threw. It is not retried. |
| Any other | What failed before the commit, such as invalid stored data, a scope that couldn't be created or a SQL error. |

You can call it again, after you corrected the cause of a failure: it replays the whole current history and gives the
header another stamp.

**`MaxAttempts` retries only a lost race,** one that `EventStreamConflicts` recognizes and whose entries all belong to
the attempt's context. A deadlock, a serialization failure, another constraint or invalid data is thrown at once, unless
[the context's execution strategy](#retrying-execution-strategies) repeats it. Two rebuilds that insert the same missing
state row lose with a unique violation. On SQL Server, set `AggregateRegenerationOptions.UniqueViolations` to
[`SqlServerUniqueViolations`](../Gloaming.EventSourcing.EntityFrameworkCore.SqlServer/README.md). Without it, or
when a classifier of your own throws, the save's own failure isn't taken for a lost race: `MaxAttempts` doesn't repeat it, but
the context's execution strategy can.

[Stock-position regeneration](../../../samples/Wholesale/Worker/Maintenance/stock-regeneration.md) is a complete
command, with exit codes and what an operator does after each outcome.

## Run a projection

`ProjectionRunner<TContext>` runs one turn or one activation of a
[committed feed](../Gloaming.EventSourcing/README.md#committed-event-feed-contract) for a reducer that writes through
EF. It takes the `EventFeed` of [PostgreSQL](../Gloaming.EventSourcing.Postgres/README.md) or
[SQLite](../Gloaming.EventSourcing.Sqlite/README.md):

```csharp
var runner = new ProjectionRunner<ReportingDatabase>(scopes, new PostgresEventFeed(location));
var generation = new ProjectionGeneration("balances", "2026-v2", "balances-reader-v2");
var turn = await runner.ProjectNextAsync(generation, new BalancesProjection(), limits, cancellationToken);

sealed class BalancesProjection : IProjection<ReportingDatabase>
{
    public async Task ApplyAsync(
        ReportingDatabase database, string generation, FeedPage page, CancellationToken cancellationToken)
    {
        foreach (var feedEvent in page.Events)
        {
            var id = feedEvent.StreamKey[0].GetGuid();
            var row = await database.Balances.FindAsync([generation, id], cancellationToken);
            if (row is null)
                database.Balances.Add(row = new BalanceView { Generation = generation, Id = id });
            row.Amount += feedEvent.Envelope.GetProperty("payload").GetProperty("amount").GetInt32();
        }
    }
}
```

Each call uses a scope of its own, with a fresh context as in [a regeneration](#regenerate-one-stream), and a
`ReadCommitted` transaction (serializable on SQLite). The runner saves what the reducer left staged, the feed advances
the checkpoint, and the runner commits both together. It commits only `Applied` and `Activated`.

### What a reducer may do

- **Write rows of its generation.** It stages them, saves them itself or runs SQL on the context's connection, always
  in the turn's transaction. The turn's credentials must be able to write every row that a page produces, and a page
  can hold events of several owners.
- **Run more than once for the same events,** because a turn that rolled back is repeated by the next one, or within the
  same call by [the context's execution strategy](#retrying-execution-strategies). So it has no outside effects, keeps
  nothing in its fields between runs and appends no source events.
- **Leave the transaction alone.** When the reducer commits, rolls back or disposes it through EF or the driver, or
  closes the connection, the turn fails with "The callback replaced or completed the owning transaction." What the
  reducer committed stays stored, and the next turn applies the same events again.
- **Bound its own work.** The page limits bound the events, not the rows that they produce.

### What the runner doesn't notice

- **Undetected changes.** With automatic change detection off, call `ChangeTracker.DetectChanges()` in the reducer. An
  edit that nothing detected is not written, and **the checkpoint still advances**.
- **A save that your own code changes.** After its save the runner checks only the tracker. A staged insert or update
  that is still pending or was detached, and a staged deletion that is still pending, fail the turn with "The
  projection save left staged writes unsaved or detached." An interceptor that accepts changes without writing them,
  detaches a deletion or rolls a savepoint back is not noticed, nor is a trigger that changes an output row or what
  the reducer writes with SQL.
- **An interceptor that ends the transaction.** The turn fails with the feed's or the driver's exception. When the
  interceptor commits after the save, or ends the transaction through EF before it, the output is stored without its
  checkpoint, and the next turn applies the same events again.
- **A transaction that the reducer replaces through ADO.NET.** Npgsql reuses its transaction object for the next
  transaction on the connection, so the runner's check passes when the reducer ends one and begins another. The
  PostgreSQL feed [fails such a turn](../Gloaming.EventSourcing.Postgres/README.md#reads-and-turns) after the save,
  and the runner rolls both back. The check can also pass when the reducer disposed the transaction and closed the
  connection, and another connection then began one on the same pooled session; that turn fails in the save or in the
  feed.
- **A `COMMIT` sent as SQL text on SQLite.** Neither the check nor
  [the feed](../Gloaming.EventSourcing.Sqlite/README.md#the-sqlite-contract) notices it. The runner's own commit then
  throws `CommitNotConfirmedException`, with the inner `SqliteException` "cannot commit - no transaction is active".
  The output and the checkpoint are stored by then, so the next turn goes on after them.

### How a turn ends

A failure is thrown as it occurred, after the transaction and scope are disposed: an event that the reducer can't
apply, a constraint, a failed save. With [retries on the context](#retrying-execution-strategies), that is the failure
of the last attempt. Nothing skips an event, so the next turn meets it again.
`CommitNotConfirmedException` means that the commit began and was not acknowledged; it names the projection and
generation. Read the stored checkpoint and pointer
([PostgreSQL](../Gloaming.EventSourcing.Postgres/README.md#inspect-state-after-an-indeterminate-commit),
[SQLite](../Gloaming.EventSourcing.Sqlite/README.md#inspect-state-after-an-indeterminate-commit)) before you decide
how to go on.

The feed's own SQL takes the default timeout of the context's connection, and the runner's save takes EF's command
timeout. On PostgreSQL the first is `Command Timeout` in the connection string, so set both. On SQLite, EF's
`CommandTimeout` option [also sets the first](../Gloaming.EventSourcing.Sqlite/README.md#the-sqlite-contract), except
on a connection that you set with `SetDbConnection`.

## Cancellation and cleanup

This applies to a regeneration, a turn and an activation.

- **Before the commit,** a cancelled call throws `OperationCanceledException` with your token on every database. When
  the driver reported a failure instead, or the driver or your code threw a cancellation with another token, that
  exception is the inner one. The operation recognizes a failure by a `DbException` in its chain.
  This covers everything before the commit, also the creation of the scope and its services.
  In its own calls to EF it also recognizes an `InvalidOperationException` or a `DbUpdateException`,
  because SqlClient can, rarely, report a cancelled command without a `DbException`. So the
  cancellation can also stand for a real database error or a conflict that arrived after it, or for
  an interceptor or a save guard that refused such a call with one of these exceptions: read the
  inner exception before you repeat the call.
  Any other failure of your reducer or your projection is thrown as it is, also the
  `InvalidOperationException` of a cancelled command that your code runs.
- **Whether you had cancelled is read when something fails,** before anything is disposed. A cancellation that comes only
  during the cleanup changes nothing about a failure before it: that one is thrown as it occurred.
- **Once the commit has begun,** cancellation is not observed. The driver's timeout bounds the commit, on PostgreSQL
  `Command Timeout` in the connection string, and the call then throws `CommitNotConfirmedException`.
- **Your own `Rehydrate` and `Evolve`** are not interrupted.
- **When disposing the transaction or the scope fails** after an acknowledged commit, the result keeps its status and
  `CleanupFailure` holds the error. It never replaces the operation's own failure. When nothing was committed and only
  the cleanup failed, it is thrown, and neither `MaxAttempts` nor the context's execution strategy repeats the
  attempt.

## Retrying execution strategies

With `EnableRetryOnFailure` on the context, or an execution strategy of your own that retries, a regeneration, a turn
and an activation run inside that strategy without a wrapper of yours. Each attempt gets a fresh scope and transaction,
and a context from that scope. The strategy decides which failures it repeats, how often and after which delay. The
operation takes it from a context in a further scope, which your scope factory creates once for each turn, activation or
attempt of `MaxAttempts`.

- **A value that your scope factory or a constructor sets in an `AsyncLocal`,** such as a tenant, holds for the whole
  attempt, until its scope is disposed, and for no other attempt. What the further scope sets is where each attempt
  starts.
- **Your code can run more than once in one call:** the scope factory, `Rehydrate`, `Evolve` and the reducer. The
  transaction of the earlier run is rolled back, but the reducer is the same object, so it keeps nothing in its fields
  between runs. None of them may have an outside effect.
- **A pooled context can be the same instance again.** EF resets its own state when the context returns to the pool.
  Fields that you added to the context are yours to reset, as with any pooled context.
- **A commit that was not confirmed is not repeated within the call,** also when the strategy itself fails after it.
  `CommitNotConfirmedException` reaches you, and the write can be stored or not. Regenerate the stream again: it replays
  the current history, so either case ends the same. For a turn, the next one goes on from the stored checkpoint and
  applies no event twice. For an activation, [read the stored pointer](#how-a-turn-ends) first.
- **When the strategy gives up,** the failure of the last attempt is thrown as it occurred, such as the driver's
  exception. EF's `RetryLimitExceededException`, or what a strategy of your own makes of the failure, doesn't replace it.
- **A failure of the strategy itself** after the operation ended counts as a cleanup failure, as the strategy threw it:
  it is in `CleanupFailure` after an acknowledged commit, and is thrown when nothing was committed.
- **Your cancellation before the first attempt or between two** starts no other one. You get
  `OperationCanceledException` with your token, whatever the strategy makes of it, also when you cancel after the last
  attempt failed and before the strategy has ended.
  The inner exception is what the strategy threw, such as `RetryLimitExceededException`, or the last attempt's failure
  when it threw nothing. A strategy's own `OperationCanceledException` with your token reaches you as it is.
  When the operation had ended without a commit, a failed cleanup is a second cause, in an `AggregateException` inside.
  When you cancel while a failed attempt is disposed, no other starts either, and you get that attempt's failure.
- **`MaxAttempts` counts lost races only.** EF's strategies don't repeat a lost race. Each of these attempts has the
  strategy's full number of retries, and `Attempts` in the result doesn't count those.

**A wrapper of your own keeps working.** Inside a strategy that you run, the operation leaves the repeats to yours, and
the two don't multiply when both derive from EF's `ExecutionStrategy`, as those of the providers do. Three things
differ:

- Your strategy repeats the whole call. One number of retries covers all of it, and each repeat counts `MaxAttempts`
  from the start.
- Exhausted retries reach you as your strategy reports them, which is `RetryLimitExceededException` with EF's.
- Whether `CommitNotConfirmedException` is repeated is then up to your strategy. Those of EF's providers leave it alone;
  one of your own must not take it for transient.

`RebuildAsync` in your own transaction needs the
[same care as an append](../Gloaming.EventSourcing.EntityFrameworkCore/README.md#retrying-execution-strategies).
