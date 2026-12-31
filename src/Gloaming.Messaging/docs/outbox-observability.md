# Outbox backlog

This guide is for a health check, a gauge or an operator's page that shows what an outbox still has to send.
One read counts the messages of one route, without claiming or changing any:

```csharp
await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
OutboxBacklogSnapshot backlog = await PostgresOutboxDiagnostics.ReadBacklogAsync(
    transaction, ExportDbContext.Outbox, "exports.render", cancellationToken);
await transaction.CommitAsync(cancellationToken);
```

`SqlServerOutboxDiagnostics` and `SqliteOutboxDiagnostics` take the same arguments. This form needs no
registration. For code that names no database and no table, register the read and take `IOutboxBacklog<TStore>`:

```csharp
services.AddPostgresOutboxBacklog<ExportDbContext>(ExportDbContext.Outbox);

// Elsewhere, with an injected IOutboxBacklog<ExportDbContext>:
var backlog = await outboxBacklog.ReadBacklogAsync(transaction, "exports.render", cancellationToken);
```

Both forms send the same statement. It runs on your transaction, at an isolation level that [your storage
package](../Gloaming.Messaging/README.md#role-contracts) accepts, and throws when it fails: an error never
looks like an empty backlog.

## What the numbers mean

Every row is compared with one database time:

| Property | Meaning |
| --- | --- |
| `ObservedAt` | That time |
| `Pending` | Not dispatched and not dead-lettered: the sum of the next three |
| `Eligible` | Available, and not leased or with an expired lease |
| `Delayed` | Available later, and not leased or with an expired lease |
| `Leased` | With a live lease. Each dispatcher holds up to its [batch size](outbox.md#the-batch-size) of them |
| `DeadLetters` | Dead-lettered; not part of `Pending` |
| `OldestEligibleAge` | The time since the oldest eligible message was queued, or null when none is eligible |

- The age counts from the first enqueue, through every lease, retry and redrive. It isn't the time that the
  message has been eligible.
- An eligible message can still be locked by another transaction, so the next dispatch may not get it.
- The numbers can be out of date at once, and two reads share no snapshot.
- The read sees your own uncommitted writes, so give monitoring a transaction of its own.
- The read goes through the pending messages of all routes and the dead letters of this one. While they are
  few beside the dispatched ones, the indexes on them let the database pass over the dispatched ones. With a
  large backlog, or another plan, it can read the whole table, the retained history included.
- On SQL Server with `READ_COMMITTED_SNAPSHOT` off, a message that changes during the read can be counted twice
  or not at all, so [don't alert on one
  reading](../Gloaming.Messaging.SqlServer/README.md#row-versioning-timeouts-and-counts).

## Authority

The read returns no message, tenant or failure text. EF query filters don't apply; grants and row security
do, where the database has them, and rows that they hide aren't counted. Authorize the route in your own
code.

On PostgreSQL a login needs `USAGE` on the schema and `SELECT` on `route_key`, `dispatched_at`,
`dead_lettered_at`, `available_at`, `lease_until` and `queued_at`.

## Health checks and gauges

The package registers no health check and no gauge. Call the read from your own:

```csharp
public sealed class ExportOutboxHealthCheck(
    DbDataSource dataSource, IOutboxBacklog<ExportDbContext> outboxBacklog) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var backlog = await outboxBacklog.ReadBacklogAsync(
            transaction, "exports.render", cancellationToken);
        return backlog.DeadLetters == 0
            ? HealthCheckResult.Healthy()
            : HealthCheckResult.Degraded();
    }
}
```

- Read one snapshot per interval, let every gauge report from it, and publish its age. Don't query from a
  gauge's callback.
- Replicas that each read the same route count the same messages, so don't add up their gauges.
- Report a failed read as unknown. Delayed messages alone are no outage.

The [inbox](inbox-observability.md) and the [due intents](due-intents.md#backlog) have a read of their own.
[Wholesale's backlog command](../../../samples/Wholesale/Worker/Broker/README.md#backlog-inspection) reads
its routes this way.
