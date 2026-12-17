# Serializing work for one entity

Different deliveries can target the same consumer entity. Choose an explicit complete entity key
when cooperating workers must exclude each other across those deliveries. Native PostgreSQL
transaction advisory locks are sufficient for this selected composition; Gloaming supplies no
library interface or reusable mechanism for it. The native operation already owns acquisition,
waiting, cancellation and release, so a wrapper with the same lifetime and arguments would add
another supported interface without adding depth. Revisit extraction only when real consumers
show repeated complexity beyond this composition.

> **Untested example.** The snippet below targets EF Core 11, Npgsql 11 and PostgreSQL 18, but
> the Gloaming repository does not compile or run it. Treat it as a starting point: the
> application owns its tests. Check same-key exclusion between real worker processes, progress
> for different keys, and lock release on commit, rollback, rollback to a pre-acquisition
> savepoint and process death. Test cancellation of a blocked waiter and recovery in a fresh
> transaction separately. Verify the restricted runtime grants too.

Use the owning module's fresh native ReadCommitted transaction. Acquire the lock **before** reading the business
state used for the decision. Hold it through the selected state/outbox save and native commit.
Rollback, connection loss and process death release a transaction lock. Committing releases it
even while the process/connection remains alive. Do not substitute a session advisory lock on a
pooled connection, release early or move the business decision to another transaction.
See PostgreSQL's [advisory-lock lifetime](https://www.postgresql.org/docs/18/explicit-locking.html#ADVISORY-LOCKS)
and [native advisory functions](https://www.postgresql.org/docs/18/functions-admin.html#FUNCTIONS-ADVISORY-LOCKS).
Rolling back to a savepoint created **before** acquisition releases that lock even while the
outer transaction remains open. Discard the old decision; reacquire and reread in a supported
fresh decision before doing more protected work. A savepoint is not evidence of continued exclusion.

## Native composition

Build the key as text: a namespace naming the module and the kind of work, then every component
of the complete entity key, including its tenant or partition components. Separate the parts
with a character no part can contain, or use fixed-format parts such as `Guid` values in `D`
format, so that two different entities never produce the same text. Key comparison is ordinal
and case-sensitive; module and scope are not inferred from optional message metadata. A
delivery ID or `GetHashCode` is not an entity key. PostgreSQL's `hashtextextended(text, 0)`, the
64-bit text hash its hash partitioning also uses, turns the text into the lock key:

```csharp
await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
string key = $"orders:fulfilment:{tenantId:D}:{orderId:D}";
await db.Database.ExecuteSqlInterpolatedAsync(
    $"SELECT pg_advisory_xact_lock(hashtextextended({key}, 0))", cancellationToken);

// Now load and decide using this transaction. Save selected effects/outbox, then commit.
```

The interpolated key is sent as a parameter. The application owns the context, transaction, key
admission, bounded execution and cleanup. Take the lock on the owning context's transaction;
don't open a separate connection for it. A non-EF caller runs the same statement with its native
connection and transaction. Each database is a separate PostgreSQL lock namespace. All
cooperating writers must build the same text for the same entity: changing the key format
during a mixed deployment needs a coordinated writer rollout, because old and new keys would not
exclude each other. A 64-bit hash collision, with another entity's key or with another lock in
the database such as Gloaming's command-receipt locks, adds unnecessary contention; it never
admits two equal complete keys at once. Advisory locking remains cooperative: raw SQL or other
writers that omit it can still change rows. Keep native concurrency predicates/constraints.

## Guarantees and limits

This supplies mutual exclusion among cooperating transactions for the same complete key. It
does **not** supply FIFO, ordering by delivery or commit/start time, fairness, deduplication,
retry policy, admission or exactly-once effects. A waiter may be cancelled or selected in a
different order. Consumers control queue order and retry/backoff if their business needs them.
Use logical command/inbox receipts separately for retained duplicate/content evidence. Recheck
current business state and permissions after acquisition; the lock grants no authority.

Use one complete entity per transaction where possible. If a decision locks several entities,
every writer must use the same total acquisition order; otherwise native deadlock detection may
abort one transaction. Keep work bounded, propagate cancellation and dispose failed transactions.
Retry only a fresh authorized decision according to consumer policy. A lost commit response may
already mean success; inspect retained business/receipt evidence, not the existence of a lock.
No generic lock table, automatic worker serialization or cleanup scheduler is installed.

Ordinary module credentials need only their selected business-table/schema permissions and
EXECUTE on the native advisory-lock and hash functions. PostgreSQL grants both to `PUBLIC` by
default; deployments that revoke them must deliberately grant required execution. No migration,
retention, superuser or BYPASSRLS authority is needed. Business tables/migrations and
reader/writer deployment remain application-owned.
