# Upgrading

For applications that move to a newer Gloaming release. The steps apply to every upgrade; the
sections after them say what to change from 0.3.0 to 0.4.0.

Review the changelog's breaking changes for every version between the current and selected
one. They describe each change but not always the consumer action; these steps catch what a
reading can miss:

1. If the selected release targets a newer .NET than the application, retarget first: the SDK
   in `global.json` and every `TargetFramework`. Then move the release-train packages that the
   selected Gloaming packages depend on ([requirements](compatibility.md)) to their
   new major, together with the application's own Microsoft.Extensions, ASP.NET Core, EF Core,
   Npgsql and `dotnet-ef` references. EF Core and ASP.NET Core packages restore only on their
   own target framework or a newer one, so the retarget comes first. Remove the references
   that restore flags with `NU1510`, because the newer shared framework contains them (on .NET
   11, the `Microsoft.Extensions.*.Abstractions`, `Options` and `Primitives` packages).
2. Move every Gloaming package to the selected version together and regenerate dependency
   locks: every lock file after a retarget in step 1, not only those that list Gloaming. A
   release can add a transitive Gloaming dependency, such as `Gloaming.Json`.
3. Rebuild every project, tests included, against the new packages. Optional parameters added
   to public methods change their compiled signatures, and a release can make a public type
   internal; the changelog names it.
4. Run `dotnet ef migrations has-pending-model-changes` for every context that maps a
   Gloaming-provided table, then add and review the migrations. Column renames and length bounds
   on provided tables reach consumers this way. Update raw SQL, grants and policies that name a
   renamed column. Tables created from published DDL text and mapped by no model, such as the
   Messaging outbox, inbox, due-intent, contribution, recurrence and workflow tables, don't reach
   this check. Run the [storage verification](../src/Gloaming.StorageVerification/README.md) after your
   migrations, also when your model maps the Messaging or command receipt tables: it lists what the
   selected release needs and a live table lacks. It doesn't report a check or an index that is left
   from an older definition, so drop what a changed one replaces. The committed feed has no
   verification: compare the selected release's script with the one in your migration. On SQLite, EF
   rebuilds a table for many changes, and what another process writes meanwhile can be lost: read
   [when a migration rebuilds a table](../src/Gloaming.EntityFrameworkCore/Gloaming.EntityFrameworkCore.Sqlite/README.md#when-a-migration-rebuilds-a-table)
   before you apply such a migration.
5. Compare each context's capability registrations, runtime grants and transaction lifetimes
   with the owning package README. Guards can start reading stored rows; the audit guard reads
   none.
6. Run the application's integration tests on the new version before deploying.
7. Deploy every host of the application together, after the migrations. Gloaming's SQL names
   the columns of the release it ships in, so a host on the new version fails before a renaming
   migration is applied, and a host still on the previous version fails after it. Rolling back
   across a renamed column needs a reverse migration you write.

## Tenant ownership and row security packages have new names

Since 0.4.0 two packages have the names of their family, and their namespaces follow. Replace the
package references and the `using`s:

| Up to 0.3.0 | Since 0.4.0 |
| --- | --- |
| `Gloaming.Persistence.EntityFrameworkCore` | `Gloaming.Tenancy.EntityFrameworkCore` |
| `Gloaming.Persistence.EntityFrameworkCore.Postgres` | `Gloaming.Tenancy.EntityFrameworkCore.Postgres` |

The old IDs get no 0.4.0, so a version update doesn't find the new ones. Left at 0.3.0 beside 0.4.0
packages, they break the [one Gloaming version](compatibility.md#one-gloaming-version) rule:
restore accepts them, and they fail at run time. The rename changes nothing stored: deployed
policies and model annotations keep their names.
`Gloaming.Tenancy.EntityFrameworkCore.Postgres` existed up to 0.3.0 with one method,
`EstablishTenantDatabaseContextAsync`, and returns with the row security that replaced it
([transaction setup](../src/Gloaming.Tenancy/Gloaming.Tenancy.EntityFrameworkCore.Postgres/README.md#the-transaction-carries-the-tenant)).

## Command receipts move to ADO.NET stores

Since 0.4.0, the receipt store of `Gloaming.CommandReceipts.EntityFrameworkCore.Postgres` is gone;
the [receipt stores](../src/Gloaming.CommandReceipts/README.md) run on the caller's transaction
([0023](adr/0023-logical-command-receipts.md)). The package ID now holds an optional
[mapping](../src/Gloaming.CommandReceipts/Gloaming.CommandReceipts.EntityFrameworkCore.Postgres/README.md)
of the PostgreSQL table for EF migrations. Raising only the version of the package is not enough: it
restores, and the 0.3.0 calls don't compile. For each module that used it:

1. Reference `Gloaming.CommandReceipts.Postgres` (or `.SqlServer` or `.Sqlite`), construct the
   store with the table's schema and name, and pass the native transaction to `AcquireAsync`
   and `RetainAsync`; an EF caller passes `Database.CurrentTransaction.GetDbTransaction()`.
   Remove the old package's `AddPostgresCommandReceipts<TContext>()`, which registered the receipt
   save capability, `ConfigureCommandReceipts` and any `ValidateCommandReceiptChanges` call. The new
   package has another method of that name, `AddPostgresCommandReceipts<TStore>(schema, …)`. It is an
   optional [registration](../src/Gloaming.CommandReceipts/README.md#registration) of the store. An old
   call doesn't compile against it, because it passes no schema. `Retain` inserts at once, so commit
   only when every write in the transaction succeeded.
2. Keep the table in a migration you own. `ConfigureCommandReceipts` mapped it in the context's
   model; remove that mapping and the next `migrations add` drops the table. Keep it in the model
   with the mapping package: reference it and call
   `ConfigurePostgresCommandReceiptTable(schema, table)` with the names that the old call used. Or
   map the same six columns yourself, as Sales does, or exclude the table from the model and keep it
   through SQL migrations. A new table comes from the mapping or from `CreateTableSql()`. A
   row-security policy for a mapped table goes on the mapped entity
   ([row security](../src/Gloaming.CommandReceipts/Gloaming.CommandReceipts.EntityFrameworkCore.Postgres/README.md#row-security)).
3. The column names are fixed. The old mapping let a context rename the scope column, and Sales
   had renamed it to `organization_key`; the stores' SQL names `scope_key`. Rename such a column
   back in a migration, which the migration of the mapping call does, and update raw SQL, grants
   and row-security policies that name it. With the mapping call, the migration also drops the
   primary key and the check and adds them under new names, and keeps the rows. Without it, a table
   with the default names and types needs no change; its constraint names differ from
   `CreateTableSql()`'s, which the stores don't read. The store's `VerifyTableAsync` compares the
   table with that text and accepts other constraint names.
4. The stores' SQL applies no EF query filter: database permissions and row security apply.
   Commands use the connection string's command timeout, not the EF context's, except on SQLite,
   where EF's `CommandTimeout` option replaces it on a connection that EF creates or that you
   pass to `UseSqlite`, not on one set with `SetDbConnection`.
5. Text admission changed. Comparison input and result payloads must be well-formed UTF-16 with
   no NUL on every database, and each at most the store's budget in UTF-8, the `maxTextBytes`
   constructor argument, 1 MiB (1,048,576 bytes) unless set. `AcquireAsync` and `RetainAsync`
   reject other input and larger results, and the `CommandReceiptContent` constructor rejects
   payloads that are not such text, as it already rejected NUL. Pass a digest of a larger
   comparison input and a reference to a larger result.
   Scope and operation text follow the same text rule and also may not end with a space. No
   stored receipt is repaired or migrated.

Gloaming does not promise to read receipts that 0.3.0 stored
([pre-1.0 versions](compatibility.md#pre-10-versions)), so try the migration on a copy of your data.

## Messaging outbox and inbox move to Gloaming.Messaging.Postgres

Since 0.4.0, PostgreSQL outbox and inbox storage is the EF-free
[`Gloaming.Messaging.Postgres`](../src/Gloaming.Messaging/Gloaming.Messaging.Postgres/README.md)
([0050](adr/0050-messaging-storage-seam.md)). `Gloaming.Messaging.EntityFrameworkCore` is the
thin EF adapter. The storage left `Gloaming.Messaging.EntityFrameworkCore.Postgres`, which now holds
an optional mapping of the tables for EF migrations; due intents and
contribution sets have [their own steps](#due-intents-and-contribution-sets-move-to-gloamingmessagingpostgres).
For each module that used the outbox or inbox:

1. Reference `Gloaming.Messaging.Postgres` and import its namespace. Name each table with a
   `StorageTable(schema, name)` and pass it to `AddPostgresOutbox`, `AddPostgresOutboxDeadLetters`,
   `AddPostgresOutboxDispatcher`, `AddPostgresInbox`, `AddPostgresInboxDeadLetters` and
   `AddPostgresInboxProcessor`, or to the stores' constructors. Optional DI registrations are scoped
   and do not resolve a context.
2. Remove `ConfigureOutbox`, `ConfigureInbox`, `ConfigurePostgresOutbox`, `ConfigurePostgresInbox`
   and any tenant ownership or query filter declared on their records; `OutboxMessageRecord` and
   `InboxMessageRecord` are gone. Review the generated migration: EF can scaffold drops for
   tables removed from the model. If keeping the tables, remove those drops, and let
   `PostgresMessagingSchema.VerifyOutboxTableAsync` and `VerifyInboxTableAsync` list the columns,
   constraints and indexes of the new DDL that the deployed tables lack. A new table comes from
   `PostgresMessagingSchema.CreateOutboxTableSql` or `CreateInboxTableSql`, copied into a
   migration you own. To keep the tables in your model instead,
   [map them again](#keep-the-messaging-tables-in-ef-migrations).
3. Replace the context extensions with static calls on the caller's ReadCommitted transaction:
   `ReadPostgresOutboxBacklogAsync` with `PostgresOutboxDiagnostics.ReadBacklogAsync`,
   `DeleteCompletedPostgresOutboxBatchAsync` with
   `PostgresOutboxRetention.DeleteCompletedBatchAsync` and
   `DeleteProcessedPostgresInboxBatchAsync` with `PostgresInboxRetention.DeleteProcessedBatchAsync`.
   Backlog now includes writes visible inside the caller's transaction. Use a separate
   ReadCommitted transaction with no pending writes for committed-only monitoring. Retention
   counts are provisional until the caller commits; rollback leaves the rows in place.
4. Dead-letter reads are SQL on the caller's transaction: EF query filters no longer apply, and
   PostgreSQL grants and row-level security still do. Restrict tenant rows with database
   policies instead of EF ownership filters.
5. Catch `System.Data.DBConcurrencyException` instead of EF's `DbUpdateConcurrencyException` for
   the intake race that observes no retained receipt three times.
6. Commands set no `CommandTimeout`: they take the connection string's `Command Timeout` instead
   of the EF context's timeout. Table names longer than 63 UTF-8 bytes now fail at construction
   or registration.
7. The dispatcher begins its transactions with ADO.NET, so EF transaction interceptors no longer
   run for them. Open its connection with `OpenDispatchConnectionAsync`, which runs
   EF's connection interceptors.
8. A retained row whose envelope can no longer be rebuilt, because its stored values fail JSON
   decoding or the current `OutgoingMessage` or `IncomingMessage` rules, is dead-lettered with
   `materialization-failed` instead of blocking the worker, and never reaches the publisher,
   handler or failure policy
   ([outbox recovery](../src/Gloaming.Messaging/docs/outbox-recovery.md),
   [inbox recovery](../src/Gloaming.Messaging/docs/inbox-recovery.md)). Include that code in
   dead-letter monitoring and in any rule that a message class is never dead-lettered.
9. The workers move from `Gloaming.Messaging.EntityFrameworkCore.Hosting` to
   [`Gloaming.Messaging.Hosting`](../src/Gloaming.Messaging/Gloaming.Messaging.Hosting/README.md),
   and their two options records become `WorkerPollingOptions` with the same delays. Their type
   parameter is no longer constrained to a context: each worker resolves a connection or
   transaction source for its store, so register the EF adapter's source for each context. The
   failure-policy and handler registrations move from `Gloaming.Messaging.EntityFrameworkCore` to
   `Gloaming.Messaging` (namespace `Gloaming.Messaging`), so a module that registers handlers or
   policies needs no Hosting reference; only the host that runs a worker takes one.
   `AddInboxFailurePolicy` takes no subscription key, because a store has one inbox policy that
   switches on `InboxFailure.SubscriptionKey`:

   ```csharp
   services.AddScoped<IOutboxConnectionSource<OrdersDbContext>, EfOutboxConnectionSource<OrdersDbContext>>();
   services.AddScoped<IInboxTransactionSource<OrdersDbContext>, EfInboxTransactionSource<OrdersDbContext>>();
   services.AddInboxFailurePolicy<OrdersDbContext, OrdersInboxFailurePolicy>();
   var polling = new WorkerPollingOptions(TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(1));
   services.AddOutboxWorker<OrdersDbContext>(polling);
   services.AddInboxWorker<OrdersDbContext>("orders.replies", polling);
   ```
10. A worker no longer faults on unconfirmed failure accounting or completion
    (`InboxFailureAccountingException`, `OutboxFailureAccountingException`,
    `OutboxCompletionException`), nor on a failed inbox commit after a recorded failure. It logs
    the exception, critical for the three, waits `FailureDelay` and polls again, so a lost
    connection no longer stops the host. A failed inbox commit after a recorded failure is now an
    error entry, no longer critical. Alert on the critical entries instead of on the host's
    exit, and drop any restart step that only served to resume such a worker
    ([worker contract](../src/Gloaming.Messaging/Gloaming.Messaging.Hosting/README.md#execution-and-failure-contract)).

## Due intents and contribution sets move to Gloaming.Messaging.Postgres

Since 0.4.0 this storage is no longer in `Gloaming.Messaging.EntityFrameworkCore.Postgres`, which
now holds an optional mapping of the tables for EF migrations. The contracts are
`IDueIntents<TStore>` and `IContributionSets<TStore>` in `Gloaming.Messaging`, and the EF-free
`Gloaming.Messaging.Postgres` implements them
([0024](adr/0024-finite-due-intent-handoff.md), [0027](adr/0027-technical-contribution-completion.md)).
With the steps below, rows stored by an earlier version are not carried over: a due intent still
pending or a set still open at the upgrade is lost, so finish or re-create that work. To keep the
tables in your model instead, [map them again](#keep-the-messaging-tables-in-ef-migrations). For each
module that used them:

1. Replace the package reference with `Gloaming.Messaging.Postgres`. The keys, definitions, values
   and results are in the `Gloaming.Messaging` namespace. An EF project that got
   `Npgsql.EntityFrameworkCore.PostgreSQL` through the old package references it directly.
2. Remove `ConfigurePostgresDueIntents` and `ConfigurePostgresContributions` from the model, then
   write a migration that drops the mapped tables and creates the new ones from
   `PostgresMessagingSchema.CreateDueIntentTableSql` and `CreateContributionTablesSql`. The new
   due-intent table also records when an occurrence was released or cancelled, in `closed_at`, which
   the new [retention](../src/Gloaming.Messaging/docs/due-intents.md#retention) compares. The row
   types `DueIntentRecord`, `ContributionSetRecord`, `ContributionRecord` and
   `RecurringIntentRecord` are gone, so a LINQ query over them needs its own mapping or SQL.
3. Replace the registrations. The due-intent registration names the outbox table, because release
   writes to it directly:

   ```csharp
   services.AddPostgresOutbox<WorkDbContext>(outboxTable);
   services.AddPostgresDueIntents<WorkDbContext>(dueIntentTable, outboxTable);
   services.AddPostgresContributionSets<WorkDbContext>(setTable, contributionTable);
   ```

   A second registration for a store now throws. `AddPostgresContributionSets` and
   `AddPostgresRecurrence` do not register due intents, so call `AddPostgresDueIntents` too.
4. Pass the transaction to every call, and await staging and registration: `intents.Stage(…)`
   becomes `await intents.StageAsync(transaction.GetDbTransaction(), …)`. Rows are written when the
   call returns, not at `SaveChangesAsync`, so a transaction that commits without a save now keeps
   them. When an operation throws, roll the transaction back. A reused key or message ID throws the
   driver's exception from the call, not `DbUpdateException` from the save. Commands take the
   connection string's `Command Timeout` instead of the EF context's timeout.
5. `ReleaseAsync` returns the released message IDs. It no longer skips, logs or refuses an
   unreadable or oversized occurrence: it copies the row, and the dispatcher dead-letters an
   unreadable one as `materialization-failed`.
6. Scope and contributor keys follow the Messaging
   [key rule](../src/Gloaming.Messaging/Gloaming.Messaging/README.md#shared-storage-rules), and
   instants must be whole microseconds. A `ContributionValue` name, which only had to be nonblank,
   now has at most 256 UTF-16 code units, no NUL and no unpaired surrogate; its constructor throws
   `ArgumentException` for any other.
7. Recurrence writes on the caller's transaction too, and its stored generations are not carried
   over. Replace the package `Gloaming.Messaging.Recurrence.EntityFrameworkCore.Postgres` with
   `Gloaming.Messaging.Postgres`, and add `Gloaming.Messaging.Cronos` for cron calendars. Remove
   `ConfigurePostgresRecurrence` from the model and create the table from
   `PostgresMessagingSchema.CreateRecurringIntentTableSql`. Register
   `AddPostgresRecurrence<TStore>(table)` beside `AddPostgresDueIntents`, or construct
   `new PostgresRecurringIntents<TStore>(table, dueIntents)`. Pass an `IntervalRecurrenceCalendar` or
   a `CronRecurrenceCalendar` and the `MissedOccurrences` policy where a `RecurrenceDefinition` was
   passed. Pass the transaction to every call and await registration: `Register(…)` becomes
   `await RegisterAsync(transaction, …)`. No `SaveChangesAsync` is needed between the operation and
   the commit.

## Keep the Messaging tables in EF migrations

Since 0.4.0, `Gloaming.Messaging.EntityFrameworkCore.Postgres` holds an optional
[mapping](../src/Gloaming.Messaging/Gloaming.Messaging.EntityFrameworkCore.Postgres/README.md) of the
PostgreSQL tables for EF migrations. An application whose 0.3.0 model mapped them can keep them
there: `dotnet ef migrations add` then alters them, without the drops and DDL text of the two
sections above, whose other steps still apply. Raising only the version of the package is not enough:
it restores, and the 0.3.0 calls don't compile. For each context:

1. Reference the package beside `Gloaming.Messaging.Postgres`.
2. Replace each mapping call. Pass the schema and table name that the old call used, also where it
   used its default name, such as `due_intents`.

   | 0.3.0 | 0.4.0, each table as a `StorageTable` |
   | --- | --- |
   | `ConfigurePostgresOutbox` | `ConfigurePostgresOutboxTable` |
   | `ConfigurePostgresInbox` | `ConfigurePostgresInboxTable` |
   | `ConfigurePostgresDueIntents` | `ConfigurePostgresDueIntentTable` |
   | `ConfigurePostgresContributions` | `ConfigurePostgresContributionTables` |
   | `ConfigurePostgresRecurrence` | `ConfigurePostgresRecurringIntentTable` |
   | `ConfigureWorkflows` | `ConfigurePostgresWorkflowTable` |

3. Run `dotnet ef migrations add` and read the migration. It renames the outbox's `owner_key` to
   `tenant_key`, `destination` in the outbox and due-intent tables to `route_key`, the inbox's
   `quarantined_at` to `dead_lettered_at` and every workflow column to `snake_case`, such as
   `WorkflowType` to `workflow_type`. It also changes keys, indexes and checks, and drops the
   `revision` column of the contribution-set and recurring-intent tables, so EF warns of a possible
   loss of data. Update raw SQL, grants and policies that name a renamed column.
4. If the due-intent table holds released or cancelled occurrences, give them a `closed_at`. Add this
   line, with your table's name, to the migration's `Up`, after the operation that adds `closed_at`
   and before the one that adds `ck_due_intent_closed`:

   ```csharp
   migrationBuilder.Sql("UPDATE app.due_intents SET closed_at = clock_timestamp() WHERE state <> 1;");
   ```

   Without it the migration fails on `ck_due_intent_closed` and changes nothing. Retention counts
   these occurrences as closed at the time of the migration.
5. Apply the migration and run the
   [storage verification](../src/Gloaming.StorageVerification/README.md).

Gloaming does not promise to read rows that 0.3.0 stored
([pre-1.0 versions](compatibility.md#pre-10-versions)), so finish pending work before the upgrade,
and try the migration on a copy of your data.

## Registrations record storage for the one verification

Since 0.4.0 the registration methods of the Messaging and command-receipt storage packages also record
their tables, and `AddPostgresTenantRls<TContext>` the row security of its context.
`VerifyGloamingStorageAsync` [compares everything
recorded](../src/Gloaming.StorageVerification/README.md#verify-everything-that-is-registered) with the
live database ([0052](adr/0052-storage-verification.md)). Nothing makes that call for you.

- **The container.** The records are keyed services, and they are added whether or not you make the call.
  A container that replaces the platform's must support keyed services. The form of the call without a
  type argument also needs `GetKeyedServices` with `KeyedService.AnyKey`.
- **The connection.** Pass one of the login that the module runs with, to the database that it uses. A
  module that registers row security fails the call on the login of its migrations.
- **The rights.** PostgreSQL needs `TEMPORARY` on the database, which every role has by default, and a
  connection that can write. SQL Server needs `VIEW DEFINITION` on each table, which a restricted login
  often lacks, and compatibility level 110 or higher. SQLite needs no right
  ([details](../src/Gloaming.StorageVerification/README.md#what-it-needs)).
- **Later upgrades.** A later version can record more or need more of a table, so an application that
  passed can fail the call after an upgrade. Make the call in a test that runs your migrations, to see
  it before you deploy.

## Exception types for stored data and conflicts

Since 0.4.0, stored data that can no longer be read is `InvalidDataException` in the cases below. A
`catch` of the old type still compiles and no longer matches, so search for these:

| What failed | 0.3.0 | 0.4.0 |
| --- | --- | --- |
| A stored workflow state or ledger can't be read | `JsonException`; a `null` entry in the ledger could be a `NullReferenceException` on a reply, or pass unnoticed | `InvalidDataException` |
| A workflow reply's payload doesn't fit its bound type, or is read as null | `JsonException` | `InvalidDataException` |
| A stored agent checkpoint is not JSON | `JsonException`, or `ArgumentException` for half a surrogate pair, which SQL Server accepts | `InvalidDataException` |
| A stored agent history is not a message list | `JsonException`, or `ArgumentException` for half a surrogate pair; a stored `null` or `null` message was not checked, and could fail later, such as with `NullReferenceException` | `InvalidDataException` |
| A retained event of the committed feed can't be parsed | `JsonException` | `InvalidDataException` |
| A projection checkpoint's stored cursor is not a v1 cursor | `FormatException`, `JsonException` or `ArgumentException` | `InvalidDataException` |
| The history snapshot that an agent session refers to is missing | `KeyNotFoundException` | `InvalidOperationException` |
| A reply or signal names a workflow that isn't stored | `InvalidDataException` | `InvalidOperationException` |

A missing agent checkpoint is still `KeyNotFoundException`, and `FeedCursor.Parse` still throws
`FormatException` for a value that you pass to it. A stored event body that can't be decoded is
`EventDecodingException`, and an unreadable outbox or inbox row is dead-lettered.

`CommandReceiptConflictException` carries the receipt's `Key`, and `ContributionConflictException`
the set's `Key` and the `ContributorId`. Code that constructs one, such as a test double, passes
these to the constructor.

## Event stores with inline state have their own base class

Since 0.4.0 `ConfigureInlineState` is gone, and with it the check of each save that a store with inline
state had to declare. For a store that called it:

1. Derive from `InlineStateEventStore` instead of `EventStore`, with the state row type as the fifth
   type argument.
2. Pass the state mapping to the base constructor, between the event mapping and the `TimeProvider`,
   and remove the call of `ConfigureInlineState`.
3. Remove `ConfigureRequiredInlineState` from the model. The mapping of the state row stays: its key,
   its foreign key to the header and the concurrency token.
4. Remove `AddEventStreamValidation` from the registration, or `ValidateEventStreamChanges` from the
   overrides of `SaveChanges`, whichever you used.

Nothing replaces that check: Gloaming no longer refuses a save in which your own code changed a header,
an event or a state row through EF.

A raw store that overrides `LoadAggregateAsync` keeps its base class. One that doesn't must now
implement it. No stored data changes. The
[store's README](../src/Gloaming.EventSourcing/Gloaming.EventSourcing.EntityFrameworkCore/README.md#load-decide-and-append)
compares the two base classes.

**A stale `expectedVersion` has another exception type,** in both kinds of store:
`DbUpdateConcurrencyException` in 0.3.0, `StreamVersionMismatchException` now. The same goes for
`InlineStateReader` when the state row is ahead of the header that you read. The new type is not a
`DbUpdateException`, so a `catch` of the old one still compiles and no longer matches. A race for a
stream that is lost at the save is still a `DbUpdateException`.

## Operations that need a closed connection

Since 0.4.0, the operations below throw `InvalidOperationException` for a context whose connection
is already open. The regenerator, inbox processor and outbox dispatcher of 0.3.0 accepted an open
one. Don't open the context's connection in the scope that these get:

- `AggregateRegenerator<TAggregate,TContext>.RegenerateAsync`, and
  `EfInboxTransactionSource<TContext>`, which begins the inbox's transaction once you register it
  (step 9 of the [outbox and inbox steps](#messaging-outbox-and-inbox-move-to-gloamingmessagingpostgres)).
  An open connection can hold a transaction begun as SQL text, which EF doesn't know of.
- `OpenDispatchConnectionAsync`, which `EfOutboxConnectionSource<TContext>` calls for the
  outbox worker. EF opens the connection, so that its connection interceptors, such as tenant setup,
  run before the dispatcher uses it.

## Reads on a transaction that ended underneath EF

Since 0.4.0, the reads below throw `InvalidOperationException` before any command for a context
whose transaction ended underneath EF: committed, rolled back or disposed through ADO.NET, or its
connection closed. The 0.3.0 readers made no such check. End the transaction through EF. A read on a
context without a transaction works.
[The check](../src/Gloaming.EntityFrameworkCore/README.md#the-callers-transaction-for-capability-authors)
names the endings that it can't see.

- `EventHistoryReader.ReadAsync` and `InlineStateReader.ReadAsync`.
- `EfChatHistoryProvider` when it provides the history, also for a session without a snapshot.
- `EfCheckpointStore.RetrieveIndexAsync` and `RetrieveCheckpointAsync`.
- `EfConversationTranscript.ReadAsync`.

## Cancelled store calls throw OperationCanceledException

Since 0.4.0, the calls below report your cancellation as `OperationCanceledException` with your
token. 0.3.0 let the exception of EF or of the driver through. Where you catch such an exception to
notice your own cancellation, catch `OperationCanceledException` instead:

- `EfChatHistoryProvider` when it provides or stores the history.
- `EfCheckpointStore.CreateCheckpointAsync`, `RetrieveIndexAsync` and `RetrieveCheckpointAsync`.
- `EfConversationTranscript.AppendAsync` and `ReadAsync`.
- `EventStore.GetForWritingAsync`, `EventHistoryReader.ReadAsync`, `InlineStateReader.ReadAsync`
  and `AggregateRebuilder.RebuildAsync`.

What you get differs from 0.3.0 in these cases:

- **SQL Server,** when the statement was already with the server, such as one that waits on a lock:
  0.3.0 threw `SqlException`, `DbUpdateException` or `InvalidOperationException`, depending on the
  moment.
- **SQLite,** when you cancel during a wait for a lock that then ends at the command timeout, because
  SQLite doesn't interrupt the wait: 0.3.0 threw EF's or the driver's exception, such as
  `DbUpdateException` for a write.
- **Every database,** when another failure arrives after you cancelled, such as a unique violation,
  or a guard or an interceptor that refuses a save with `InvalidOperationException`. That failure is
  the inner exception of the cancellation, so a `catch` for it no longer matches. The cancellation
  doesn't tell whether the save took effect.

`AggregateRebuilder.RebuildAsync` differs. In 0.3.0 it only read and staged its repair, and you
saved it, so a cancelled call threw no `DbUpdateException` and no refusal of a save: those came from your
own `SaveChangesAsync`. Since 0.4.0 the call saves the repair itself. Drop that save: a `catch` that
noticed your own cancellation around it belongs around the call.

A refusal that a call makes before its first statement, such as for an ended transaction, can still
be `InvalidOperationException`. What you run yourself reports as EF does: your own
`SaveChangesAsync`, also the one after `EventStore.AppendAsync`, and the queries of your own
`LoadAggregateAsync`.

Tests hold the new behaviour on SQL Server and PostgreSQL with statements that wait on a lock, on
SQLite with a history store that waits for the write lock, on all three with a save that an
interceptor refuses, and for each exception type with constructed exceptions.

## Save capabilities run through the save coordinator

Since 0.4.0 the public `Validate…Changes` methods that a context's save overrides called are gone.
Command receipts and the Messaging outbox, inbox, due intents, contribution sets and recurrence no
longer take part in a save: their stores write on the caller's transaction
([0023](adr/0023-logical-command-receipts.md), [0050](adr/0050-messaging-storage-seam.md)).
Workflows no longer take part either: they write on the caller's transaction too
([0014](adr/0014-bounded-durable-continuations.md)). Every other save capability's guard runs in the
[save coordinator](../src/Gloaming.EntityFrameworkCore/README.md), which the capability's
registration installs.
For each context:

1. Remove the `Validate…Changes` calls from its save overrides, including any outbox, inbox,
   receipt or workflow call; the save coordinator runs the remaining guards once their capability is
   registered. Keep the context's own checks: they now run before the Gloaming guards rather
   than between them. With automatic detection off, Gloaming no longer detects your changes:
   neither the save coordinator nor any Gloaming guard scans the tracker, and staging operations
   detect only the rows they change. An undetected edit to an `Unchanged` entry is neither
   validated nor saved. Call `ChangeTracker.DetectChanges()` before your own checks and before
   saving, as native EF requires.
2. Register every capability its model declares, in every composition that registers the
   context. Each registration's type argument is its context.
3. Register the capabilities after `AddDbContext` or `AddDbContextFactory` if the context has
   interceptors that add or edit rows. Registered before, the guards run first, and a row that such
   an interceptor adds or edits is saved unchecked. The registrations install the save coordinator
   on the options the container builds:

   ```csharp
   services.AddDbContext<OrdersDbContext>(options => options.UseNpgsql(connection));
   services.AddTenantOwnershipSaveGuard<OrdersDbContext>();
   services.AddAuditSaveGuard<OrdersDbContext>();
   services.AddPartitionedRecordsSaveGuard<OrdersDbContext>(db => db.RequiredOrganizationKey);
   ```

   Options built outside the container need `UseGloamingSaveCoordinator`, with a provider that
   holds the context's registrations: a writer that opens a context on its caller's connection, or a test
   that constructs a context directly. The save coordinator never opens, commits or rolls back a
   transaction, so the context keeps the caller's connection and transaction:

   ```csharp
   // In OrderWriter.RecordAsync, using the injected operation provider:
   var connection = transaction.Connection
       ?? throw new InvalidOperationException("Recording an order requires an active transaction.");
   var options = new DbContextOptionsBuilder<OrdersDbContext>()
       .UseNpgsql(connection)
       .UseGloamingSaveCoordinator<OrdersDbContext>(services)
       .Options;
   await using var db = new OrdersDbContext(options, tenants);
   await db.Database.UseTransactionAsync(transaction, cancellationToken);
   // … stage changes, then save; the caller commits.
   await db.SaveChangesAsync(cancellationToken);
   ```

   Options used only to migrate, such as design-time factories and setup that calls
   `MigrateAsync`, need no save coordinator. A context registered with
   `AddPostgresTenantRls` must migrate with options built by hand: resolved from the
   container it fails with `Tenant context has not been initialized.`
   ([deployment](../src/Gloaming.Tenancy/Gloaming.Tenancy.EntityFrameworkCore.Postgres/README.md#deploy-policies-apply-then-verify)).
   EF applies every `AddDbContext` and `ConfigureDbContext` configuration of a context in
   registration order, so a later registration that only adds interceptors, as integration tests
   often do, keeps the save coordinator that the module's registration installed. Those
   interceptors run after its guards, so a row they add or edit is saved unchecked.
4. Don't save the context being saved from inside a capability, for example from an event
   reaction handler that injects it. That nested save fails with
   `Nested saving during a capability is unsupported.`; the outer save then fails too, and every
   later save in that context lease fails with the same message, even when the capability
   swallowed the error, so continue with a fresh context. Any other failure in the save
   coordinator no longer faults the context: after a guard's rejection or a cancellation, the
   same context can save again once the cause is fixed, and a test can assert a second guard
   failure on it. Event reactions keep state, so they still ask for a fresh scope after any error.

The installed save coordinator reads a context's declared capabilities from its current model:
the `Gloaming:Requires:` annotations. The model snapshot shows them too, but it is only a clue,
because it can lag the model. When a registration is missing, the save fails before any Gloaming
capability runs with
`Register the '<key>' capability for <context> with services.<registration>.` The context's own
save override has already run by then. Options without the save coordinator get no coordinator
validation: no registration check and no registered guard. That is so for options built by hand
without the call and for a context with no capability registered, so check every place that builds
options and every context.

Preserve original fixtures and verify native readers and provider behavior after dependency
updates, even when the Gloaming implementation is unchanged. Regenerate fixtures only for a
separately reviewed application contract, never to conceal an incompatible reader.

Messages and contribution values are limited to 64 JSON containers; no data rewrite is supplied.
Each store that writes them also limits their JSON text to its budget, 1 MiB of UTF-8 unless the
store sets another, counted as given. Event store appends apply the same depth and size limits to
event payloads; audit entries apply the depth limit to their details, and audit staging the size
limit. None of these values can repeat a property name within an object or contain a number whose
positional form is more than 320 characters longer than written, such as `1e400`; every finite
`double` is admitted as `System.Text.Json` writes it. A conversation transcript applies only the size
limit: it refuses a payload over its budget, 1 MiB unless set, with `JsonException`. Readers of
retained rows don't apply the size budget. `Gloaming.Messaging`,
`Gloaming.EventSourcing.EntityFrameworkCore`, `Gloaming.Auditing.EntityFrameworkCore` and
`Gloaming.Conversations.EntityFrameworkCore` restore [`Gloaming.Json`](../src/Gloaming.Json/README.md)
as a dependency; it implements these limits and does not rewrite stored JSON
([durable JSON admission](adr/0034-durable-json-admission.md)).
No retained-data migration is supplied before
1.0. Update exact package versions, feed configuration, locks, adoption metadata and
documentation together.

Library proofs cover their documented mechanisms. Final application acceptance includes the
consumer's own model/migration comparison, restricted-role enforcement, payload readers,
native recovery, audit/delivery/inference behavior and affected user journeys against the
actual delivered hosted version. Local package evidence cannot certify a later hosted release.
