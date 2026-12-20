# Outbox backlog

Read a route's visible retained work without claiming, publishing or registering recovery:

```csharp
await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
OutboxBacklogSnapshot backlog = await PostgresOutboxDiagnostics.ReadBacklogAsync(
    transaction, ExportDbContext.Outbox, "exports.render", cancellationToken);
await transaction.CommitAsync(cancellationToken);
```

The example uses the [PostgreSQL storage package](../Gloaming.Messaging.Postgres/README.md);
`SqlServerOutboxDiagnostics` and `SqliteOutboxDiagnostics` take the same arguments. The read
runs one statement in the caller's open transaction (ReadCommitted on PostgreSQL and SQL Server)
and rejects any other isolation level with `InvalidOperationException`; an EF caller can
pass a transaction it began through a context. It parameterizes one exact
nonblank route selected by admitted consumer code. No producer, publisher, worker, logging,
health, metrics or recovery registration is required. SQL/permission/cancellation failures
throw; they do not fabricate an empty result.

## Snapshot meaning and authority

One aggregate SELECT uses a single database statement time for all comparisons.
The result contains no message identity, envelope, payload, owner, lease token, failure code
or exception detail:

| Property | Meaning |
| --- | --- |
| ObservedAt | Database statement time used to classify visible rows. |
| Pending | Undispatched work excluding dead letters: Eligible + Delayed + Leased. |
| Eligible | Pending work available by ObservedAt, with no unexpired lease. |
| Delayed | Pending work with future availability and no unexpired lease. |
| Leased | Pending work with an unexpired lease, regardless of availability. |
| DeadLetters | Undispatched stopped work, separate from Pending. |
| OldestEligibleAge | ObservedAt minus the oldest original QueuedAt among eligible rows; null if none, clamped at zero. |

Age includes time spent in earlier leases, delays and operator-retry cycles. It is not a
continuous waiting duration, confirmation of transport acceptance or end-to-end latency.
Expired leases move into Eligible or Delayed according to availability. Completed rows are
excluded. A retained dead letter can still have an obsolete external publisher in flight.

The read takes no leases. Its visibility and locking are the database's: on PostgreSQL it takes
no row locks, and ReadCommitted includes changes committed before the statement began and the
caller's own earlier writes, even if uncommitted; each storage package states its own reads
([SQL Server](../Gloaming.Messaging.SqlServer/README.md#transactions-and-isolation),
[SQLite](../Gloaming.Messaging.Sqlite/README.md#dead-letters-retention-and-diagnostics)).
For committed-only monitoring, use a separate transaction with no pending writes,
as in the examples here. On PostgreSQL the read can include a row another transaction currently
locks, and its result may become stale immediately. Eligible is a state classification, not a promise that
a dispatcher can acquire that row next. Separate route/host observations have no shared snapshot.
NoWork still does not mean an empty backlog. Observation changes no Attempts, Revision, failure
or retry state.

Database grants and row security, where the database has them, define visible rows. EF query
filters are **not** applied. Admission
must authorize both route and credential/RLS context; a route parameter alone grants no
authority. On PostgreSQL, metadata-only readers need schema USAGE and SELECT on route_key,
dispatched_at, dead_lettered_at, available_at, lease_until and queued_at; the proofs establish
these grants only there. Payload/identity SELECT and lifecycle UPDATE are unnecessary. Dispatch
credentials already read these columns, and the library reconciles no permissions. The read
counts pending rows through the pending index and dead letters through the dead-letter index,
so its cost follows the pending backlog of every route and the route's own dead letters, never
the dispatched rows that retention keeps.

## Health checks and gauges

The package registers no health check, meter or sampler. Call the read from the host's own
wiring, for example a native health check whose threshold is the consumer's choice:

```csharp
public sealed class ExportOutboxHealthCheck(NpgsqlDataSource dataSource) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var backlog = await PostgresOutboxDiagnostics.ReadBacklogAsync(
            transaction, ExportDbContext.Outbox, "exports.render", cancellationToken);
        return backlog.DeadLetters == 0
            ? HealthCheckResult.Healthy()
            : HealthCheckResult.Degraded();
    }
}
```

A gauge should report one cached snapshot per sampling interval, not query from its callback,
and should expose how old that snapshot is. Separate instruments read from one snapshot share
its partition; separate reads do not. Replicas that each sample the same route can observe
overlapping work, so summing their gauges double-counts it. Read failures throw; report them as
unknown rather than as an empty backlog. Pending delayed work alone need not indicate an outage.
Neither a health check nor a sampler restarts workers or retries messages.

[Restricted Sales inspection](../../../samples/Wholesale/Worker/Broker/sales-outbox-dispatch.md#backlog-inspection)
uses the callable read for fixed routes without a broker. [Completed-outbox retention](outbox-retention.md)
does not change these observations or grant maintenance authority to a metadata reader.
