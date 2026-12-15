# Native EF messaging composition

References Messaging, Gloaming.EntityFrameworkCore and native EF Core Relational and DI abstractions.
Optional workers live in [Gloaming.Messaging.EntityFrameworkCore.Hosting](../Gloaming.Messaging.EntityFrameworkCore.Hosting/README.md).
No Npgsql, broker, Events, EventSourcing, Persistence or Tenancy dependency.

For [shared save composition](../../Gloaming.EntityFrameworkCore/README.md), ConfigureOutbox/ConfigureInbox
declare their per-context model requirements. Register AddOutboxValidation<TDbContext>() and/or
AddInboxValidation<TDbContext>(), then install ConfigureGloamingCapabilities<TDbContext>(provider)
in scoped native options. Existing validation runs after preparation. Producer/processor/worker
registrations remain separate; this does not enable delivery. Explicit save overrides below remain
a supported alternative. Choose one integration for each validator.

`IOutbox<TDbContext>`/`EfOutbox<TDbContext>` enqueue a provided `OutboxMessageRecord` in the
caller's explicit native transaction. They do not save, commit, dispatch or open a producer
transaction. DbSet declarations are optional; use native Set<OutboxMessageRecord>().

`ConfigureOutbox(model,schema,table)` supplies the relational shape; provider configuration
must specialize payload/time storage. Use [ConfigurePostgresOutbox](../Gloaming.Messaging.EntityFrameworkCore.Postgres/README.md)
for the currently supported runtime. No second provider is certified by this base mapping.

Call `ValidateOutboxChanges()` before base in SaveChanges(bool) and
`ValidateOutboxChangesAsync(cancellationToken)` in SaveChangesAsync(bool,CancellationToken). They
reject edits and deletes of tracked outbox rows through EF. `Enqueue` needs the caller's native
transaction to be active, and an added row is saved only in that active transaction, by the shared
`Pinned`
[transaction requirement](../../Gloaming.EntityFrameworkCore/README.md#staged-participation-for-capability-authors):
a native transaction committed, rolled back or disposed underneath EF's wrapper, or whose
connection closed, has ended. The row must keep its envelope and leave its lifecycle unassigned,
because technical initial timestamps and counters are database-generated. While the enqueuing
transaction is current, a row EF already reports as saved, `Unchanged`, must still match its
stored row: the guard reads it by `message_id` through the
[shared stored reads](../../Gloaming.EntityFrameworkCore/README.md#staged-participation-for-capability-authors)
(`StoredRead.KeyAndGenerated`) and compares the key and every generated column, which for the
provided mapping are `queued_at`, `available_at`, `revision`, `failure_count`,
`failures_since_redrive` and `redrive_count`. A business save after premature `AcceptAllChanges`,
or after a savepoint rollback undid the insert, therefore rejects with
`An unchanged outbox participant must already match stored values in the original transaction.`
A producer that saves again in that transaction needs `SELECT` on `message_id` and those
columns, and no payload `SELECT`. Once EF's enqueuing transaction is no longer current, a later
save in another transaction, or with none, neither reads nor rejects the row, because the
dispatcher may already have advanced its stored lifecycle. While that wrapper is current, an
`Unchanged` row also needs its native transaction active. The guard tells transactions apart by
EF's transaction object: after `UseTransaction(null)` and a later `UseTransaction` of the same
native transaction, EF's new wrapper doesn't match, so the row counts as no longer current. A row
detached before a later save stays outside the check too.
No base context or implicit interceptor installs these obligations without the explicit shared
configuration. Omitted guards, bulk/raw SQL and external writers are outside this contract.

`IOutboxDispatcher<TDbContext>` supplies one separately callable dispatch operation.
NoWork means no eligible row was claimed at that moment; Published means acceptance plus
guarded completion; FailureRecorded means a publication or rebuild failure was recorded under
the claim's fence; ClaimLost means the fence was lost first, and can follow successful
acceptance and permits later delivery. An exception means no durable outcome is known.

Callable dispatch requires no worker or Hosting dependency. Hosts can supply their own loop
or select the [optional hosting package](../Gloaming.Messaging.EntityFrameworkCore.Hosting/README.md)
for polling, fresh scopes, cancellation and supervision.

Optional IOutboxFailurePolicy selects delayed retry or dead-letter state after publication errors.
An unreadable retained envelope is dead-lettered under the same lease fence without calling the
publisher or its policy. Attempts counts committed claims; publisher failures do not prove
transport rejection. Independently registered IOutboxDeadLetters concentrates bounded metadata
List/Get and revision-conditional retry of the unchanged envelope. Unconfirmed failure
accounting and unconfirmed completion throw typed faults; see
[accounting and completion faults](../docs/outbox-recovery.md#accounting-and-completion-faults-supervision)
and [outbox recovery, authority and deployment](../docs/outbox-recovery.md).

OutboxBacklogSnapshot is detached aggregate metadata: pending/eligible/delayed/leased and
dead-letter counts, database observation time and nullable oldest eligible age. The PostgreSQL
package supplies its callable read independently of dispatch/recovery. Health, sampling,
instrument names and alert thresholds stay consumer wiring; see
[backlog and worker health](../docs/outbox-observability.md).

Inbox composition is independent: IInbox<TDbContext> retains delivery in a caller-owned
native transaction; IInboxProcessor<TDbContext> owns the separate processing save/commit.
Optional subscription-keyed IInboxFailurePolicy selects delayed retry or dead-letter state for
handler, save and completion failures using durable confirmed-failure counts; an envelope that
cannot be rebuilt is dead-lettered with `materialization-failed` without it. Independently registered IInboxDeadLetters supplies bounded
metadata list/detail and receipt-generation/revision-conditional retry; caller authorization
remains consumer wiring. ReceiptId distinguishes a retained receipt from later intake after
deletion; retry requires both ReceiptId and revision.
AddInboxHandler<TDbContext,THandler>(subscriptionKey) binds a consumer-owned scoped handler
through native keyed DI. The handler stages bounded local effects on that context, including
optional outbox work. It does not commit or perform external effects. There is no public lease
or prepared-message handle. AddInboxWorker<TDbContext>(subscriptionKey,options)
is selected from the optional hosting package and uses fresh scopes, native logging and cooperative cancellation.
An InboxFailureAccountingException retains delivery identity and both original errors when
failure accounting is unconfirmed. It faults the optional inbox worker without another poll;
native host supervision decides whether the host stops. The library installs no host-wide
setting. A recorded handler failure returns FailureRecorded; the worker polls again at once and
the recorded retry delay holds back that delivery, unless it is zero.

ConfigureInbox supplies relational mapping, specialized by ConfigurePostgresInbox for the
supported runtime. Call ValidateInboxChanges in both save overrides: tracked inserts/edits/
deletes of provided records reject. Native intake/completion owns lifecycle SQL; no inbox weak
registry or transaction field is needed. DbSet properties are optional.

The PostgreSQL package separately supplies [finite processed-receipt cleanup](../docs/inbox-retention.md).
Only processed work qualifies. Deletion ends envelope/deduplication evidence and permits old
delivery to execute again; consumer semantic idempotency can outlive the receipt.

Keep domain eligibility, whole-operation retry, tenant admission and deployment policy with
the consumer. Producer/intake final save/commit remain explicit; the processor owns its bounded
local processing transaction. See [inbox setup](../docs/inbox.md),
[failure/recovery obligations](../docs/inbox-recovery.md) and
[complete obligations](../docs/capabilities.md).

See [durable message observability](../docs/observability.md) for optional W3C context and its columns, native
activity/meter names, failure logs and host-owned exporter configuration.

## Provided-table mapping check

`ProvidedTable.RequireMapping<TRecord>` holds a context's mapping of a provided Messaging table
to what its `Configure*` method maps, whatever the EF provider. The PostgreSQL, recurrence and
workflow packages call it when they construct an operation; a package that provides its own
Messaging table calls it the same way. It applies the `Configure*` method to an empty model built
with the context's provider conventions and compares the context's design-time model with it,
once per model and without opening a connection. These must match:

- the table, schema and key;
- each property's column name, store type, length, precision, scale, Unicode and fixed-length
  facets, collation, default, computed SQL, value generation, save behavior, nullability and
  concurrency token, and the value converter's type and provider CLR type (its delegates are not
  compared, so a `Configure*` method that needs a particular conversion declares a converter type
  of its own, as `ConfigureWorkflows` does for the operation ledger);
- the foreign keys, exactly;
- each declared index's uniqueness, filter and columns, and each declared check constraint's
  SQL.

A context may add indexes, check constraints, annotations, grants and RLS policies. Extra or
shadow properties, added foreign keys, inheritance, owned, split, view or shared-table mappings
and any other change above fail with `InvalidOperationException`. Index names, key and
foreign-key constraint names, index methods and sort order, and column comments are not
compared. The comparison model does not apply the context's `ConfigureConventions`, so a
pre-convention setting that changes one of these columns, such as a default string length,
fails the same way.

The caller passes its `Configure*` method with the schema and table names the context maps,
and the tenant property it accepts tenant ownership of, if any; tenant ownership makes that
column required and a concurrency token. Query filters are not compared: each caller checks
them itself.

```csharp
ProvidedTable.RequireMapping<RecurringIntentRecord>(
    database,
    nameof(PostgresRecurrenceConfiguration.ConfigurePostgresRecurrence),
    model => model.ConfigurePostgresRecurrence(schema, table));
```

The check lives in this package rather than `Gloaming.EntityFrameworkCore` because it compares
relational table, column and constraint metadata, which needs EF Core Relational.
