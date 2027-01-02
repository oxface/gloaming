# Upgrading

For applications that move to a newer Gloaming release. The steps apply to every upgrade; the
sections after them say what to change for one release each.

## Steps for every upgrade

Read the changelog's breaking changes for every version between your current one and the selected
one, with the sections that they link to. These steps catch what a reading can miss:

1. **Retarget first** if the selected release targets a newer .NET than the application: the SDK in
   `global.json` and every `TargetFramework`. Then move the release-train packages that the selected
   Gloaming packages depend on ([requirements](compatibility.md)) to their new major, together with
   your own Microsoft.Extensions, ASP.NET Core, EF Core, Npgsql and `dotnet-ef` references. EF Core
   and ASP.NET Core packages restore only on their own target framework or a newer one. Remove the
   references that restore flags with `NU1510`: the newer shared framework contains them.
2. **Move every Gloaming package to the selected version together,** and regenerate the lock files:
   every one after a retarget, not only those that list Gloaming. An ID that the release no longer
   has gets no new version, so a version update doesn't find it: look for each of your IDs in the
   release's package table. An old ID left behind restores and builds beside the new packages and
   fails at run time, with `TypeLoadException` or `MissingMethodException`: when it registers its
   services, when the host starts, or only at the first call. So a clean start proves nothing.
3. **Rebuild every project,** tests included. An optional parameter added to a public method changes
   its compiled signature, so an assembly built against the old version fails to find it.
4. **Bring the database to the release's tables.** Run
   `dotnet ef migrations has-pending-model-changes` for every context that maps a Gloaming table,
   then add and review the migrations. A table that no model maps, created from published DDL text,
   doesn't reach this check. Update raw SQL, grants and policies that name a renamed column.
   - After your migrations, run the
     [storage verification](../src/Gloaming.StorageVerification/README.md), also when your model maps
     the tables. It lists what the release needs and a live table lacks. It doesn't report a check or
     an index left from an older definition, so drop what a changed one replaces.
   - The committed event feed has no verification: compare the release's script with the one in your
     migration.
   - On SQLite, EF rebuilds a table for many changes, and what another process writes meanwhile can
     be lost: read [when a migration rebuilds a
     table](../src/Gloaming.EntityFrameworkCore/Gloaming.EntityFrameworkCore.Sqlite/README.md#when-a-migration-rebuilds-a-table)
     first.
5. **Compare each context's registrations, runtime grants and transactions** with the README of the
   package that they belong to. A release can need other rights, or another lifetime of the context.
6. **Run the application's integration tests** on the new version before you deploy.
7. **Deploy every host together, after the migrations.** Gloaming's SQL names the columns of the
   release it ships in: a host on the new version fails before a renaming migration is applied, and
   one on the previous version fails after it. Going back across such a migration needs a reverse
   migration that you write.

## From 0.5.0 to 0.6.0

### Event reactions without their declaration

| What 0.5.0 accepted | What to change |
| --- | --- |
| `AddEventReactions` for a context whose model lacks `HasEventReactions()`. The events of its entities and sources stayed unhandled without an error | Every save of the context throws `InvalidOperationException`, with or without events, before anything is written. Call `modelBuilder.HasEventReactions()` in its `OnModelCreating`; that changes no table, so it needs no migration. If the context needs no reactions, remove the registration |

**The check covers the options that EF's dependency injection builds:** `AddDbContext`, `AddDbContextFactory` and their
pooled forms. On options that you build yourself with `UseGloamingSaveCoordinator`, such a save still succeeds and the
events stay unhandled, so look for the missing call there yourself.

### Stream versions in the PostgreSQL event feed

The feed on PostgreSQL now refuses a transaction that leaves a gap in the versions of a stream or fills one later.
SQLite already refuses both. An application that writes events only through the event store changes nothing in its
code.

| What 0.5.0 accepted | What to change |
| --- | --- |
| A writer of your own, in code or SQL, that skips a version of a stream or inserts a missing one in a later transaction | Its **commit** fails with `Feed capture requires each stream's next version` and SQLSTATE `P0001`, and nothing of the transaction stays. Write each stream's versions from 1 without a gap. Within one transaction their order doesn't matter, unless it runs `SET CONSTRAINTS ALL IMMEDIATE`: the feed then checks each later event at its insert |

**An installed feed changes only when you add the check to it.** The queries and the statement below use the schema
`feed`: put yours in its place.

First find the streams with a gap:

```sql
SELECT source, stream_key, max(version) AS highest_version, count(*) AS events
FROM "feed"."feed_entries"
GROUP BY source, stream_key
HAVING max(version) <> count(*);
```

With the check, a missing version can't be inserted any more. If a writer of yours still has it, let it finish
first; the feed delivers that event after the later ones. New events of such a stream are captured as before,
from its highest version on. The query doesn't list a stream whose missing version has already arrived late: its
events stay in the order in which the feed captured them.

Nor does it list a stream whose last events the feed missed, because somebody had disabled or dropped the capture
trigger. The next append to such a stream is refused, also through the event store. This query finds the missed
events. Run it for each source, with its name, its table and its primary key columns in the order of the key:

```sql
SELECT s.*
FROM "app"."ledger" s
WHERE NOT EXISTS (
    SELECT 1 FROM "feed"."feed_entries" e
    WHERE e.source = 'ledger' AND e.event_sort = jsonb_build_array(s."id")::text);
```

A feed that missed events can't take them up later. Replace it with a new feed, which starts with all stored rows.

Then run this statement as the migration owner, in a migration of its own. It waits for transactions that have
captured events, and new ones wait until the migration commits. From then on every commit is checked, also that of a
writer that was waiting. The statement changes nothing when the feed has the check already, such as when your first
migration just created it with the new script:

```sql
DO $upgrade$
BEGIN
IF EXISTS (SELECT 1 FROM pg_catalog.pg_trigger
    WHERE tgrelid = '"feed"."feed_entries"'::regclass AND tgname = 'gloaming_feed_version')
THEN RETURN; END IF;

CREATE FUNCTION "feed"."require_next_version"() RETURNS trigger LANGUAGE plpgsql SECURITY DEFINER
SET search_path = pg_catalog, pg_temp SET enable_sort = off AS $g$
BEGIN
    IF coalesce((SELECT e.version FROM "feed"."feed_entries" e
            WHERE e.source = NEW.source AND e.stream_sort = NEW.stream_sort AND e.version < NEW.version
            ORDER BY e.version DESC LIMIT 1), 0) <> NEW.version - 1
        OR (SELECT e.position FROM "feed"."feed_entries" e
            WHERE e.source = NEW.source AND e.stream_sort = NEW.stream_sort AND e.version > NEW.version
            ORDER BY e.version LIMIT 1) < NEW.position
    THEN RAISE EXCEPTION 'Feed capture requires each stream''s next version'; END IF;
    RETURN NULL;
END $g$;
REVOKE ALL ON FUNCTION "feed"."require_next_version"() FROM PUBLIC;
CREATE CONSTRAINT TRIGGER gloaming_feed_version AFTER INSERT ON "feed"."feed_entries"
    DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION "feed"."require_next_version"();
END $upgrade$;
```

Run the first query again afterwards. It then also lists a gap that a writer committed while the statement waited.

## From 0.4.0 to 0.5.0

### Messaging registration

| What 0.4.0 accepted | What to change |
| --- | --- |
| Under one store key, an outbox, a dispatcher and outbox dead letters with different tables, or an inbox, a processor and inbox dead letters with different tables | The second registration throws `InvalidOperationException`, so the application doesn't start. Name one table. If you use a second table on purpose, for example to drain an old one, register its roles, and the worker, handlers and policies that serve it, [under a second store key](../src/Gloaming.Messaging/Gloaming.Messaging/README.md#registration) |
| Under one store key, due intents whose `outbox` is another table than that of the outbox, the dispatcher or the outbox dead letters | The second registration throws `InvalidOperationException`. Name the store's own outbox table. Messages already released into the other table stay there: if you still want them, dispatch that table under a second store key until it is empty. If the separate outbox is on purpose, register the due intents under the store key of the dispatcher that reads it, resolve `IDueIntents<TStore>` with that key, and move the recurring intents and contribution sets that use them too. Contribution sets then also write their notices to that key's outbox. To keep the split under one key, construct the due-intent store and register it yourself, and call `VerifyDueIntentTableAsync` for its table, which `VerifyGloamingStorageAsync` then doesn't cover |

### The inbox table on SQL Server

**The inbox's dead-letter index on SQL Server includes `processed_at`.** Change it on every inbox table
before you deploy. A mapped table gets the change in its next migration. For a table created from the DDL
text, run this with your table's name:

```sql
CREATE INDEX [ix_dead_letters] ON [billing].[inbox] (subscription_key, producer_key, dead_lettered_at, message_id)
    INCLUDE (processed_at)
    WHERE processed_at IS NULL AND dead_lettered_at IS NOT NULL
    WITH (DROP_EXISTING = ON);
```

The index is filtered, so the session needs `QUOTED_IDENTIFIER` on. `sqlcmd` connects with it off, and the
statement then fails with error 1934: run it with `sqlcmd -I`.

The statement blocks every read and write of the inbox until its transaction ends, and may read the whole
table. Give it a migration of its own and run it when the inbox is quiet. On Enterprise edition and Azure
SQL, use `WITH (DROP_EXISTING = ON, ONLINE = ON)` for a large inbox in use: it blocks only briefly at its
start and end, but waits for open write transactions there. In an EF migration, add
`.Annotation("SqlServer:Online", true)` to the `CreateIndex` call; EF then writes
`WITH (ONLINE = ON, DROP_EXISTING = ON)`.

The storage verification of 0.5.0 fails until the index is changed. A host still on 0.4.0 works with the
changed index, but its verification reports the old index as missing. If it verifies at startup, it can't
start again after the migration.

### Outbox failure policies

| What 0.4.0 gave a policy | What it gets now, and what to change |
| --- | --- |
| After the [publication's deadline](../src/Gloaming.Messaging/docs/outbox.md#the-time-a-publication-has), an exception of the publisher that is or contains a `DbException`, as it was thrown | A `TimeoutException` with that exception inside, also for a database error that has nothing to do with the deadline. An `IOutboxFailurePolicy` that matches the driver's type, for example to dead-letter a duplicate, also reads `InnerException` of a `TimeoutException`. `PublicationFailure` of an `OutboxFailureAccountingException` changes in the same way |

### Inbox workers and retrying execution strategies

| What 0.4.0 accepted | What to change |
| --- | --- |
| An inbox worker with the EF adapter's transaction source over a context with `EnableRetryOnFailure`, or with another execution strategy that retries. `UseAzureSql` of EF's SQL Server provider and `AddNpgsqlDbContext` of Aspire's Npgsql integration turn retries on by default | The host doesn't start: `StartAsync` of the worker throws `InvalidOperationException`. [Turn retries off](../src/Gloaming.Messaging/Gloaming.Messaging.EntityFrameworkCore/README.md#turn-retries-off) for that context in the host that runs the worker; the worker tries a failed delivery again without them. This also holds for handlers that 0.4.0 processed, because they ran nothing that EF refuses there: only ADO.NET commands on `InboxDelivery.Transaction`, a Gloaming workflow, or `Database.ExecuteSqlRawAsync`. An `EfInboxHandler`, and a handler that queried or saved through the context, failed in each attempt, and each failure counted against its delivery: [redrive](../src/Gloaming.Messaging/docs/inbox-recovery.md#authorized-redrive-of-retained-work) those that your failure policy dead-lettered |
| A transaction source of your own that calls `EfInboxTransactionSource<TContext>` | It compiles and runs as before. Implement `VerifyInboxStep` and call the one of the EF source, so that the worker refuses such a context at startup for you too |

### Projections, regeneration and retrying execution strategies

| What 0.4.0 threw | What to change |
| --- | --- |
| `RetryLimitExceededException`, with the driver's exception inside, when `ActivateAsync`, `ProjectNextAsync` or `RegenerateAsync` could not begin its transaction over a context with a retrying execution strategy, such as that of `EnableRetryOnFailure`, for example because the database was unreachable or busy, and the retries were exhausted | The driver's exception, such as `NpgsqlException` or `SqliteException`, as for every other failure. A `catch` of `RetryLimitExceededException` around the call still compiles and no longer matches: catch `DbException` or the driver's type. If you run the call inside an EF strategy of your own, keep the `catch`: that strategy still throws its `RetryLimitExceededException`. [Retrying execution strategies](../src/Gloaming.EventSourcing/docs/maintenance.md#retrying-execution-strategies) says what else such a context does now |
| The driver's exception, an exception of your own with a `DbException` in its chain, or a cancellation with another token, when you cancelled one of these calls while its scope, context or services were created. This holds without retries too | `OperationCanceledException` with your token, and that exception inside, as for the rest of the call. Catch `OperationCanceledException` |

### Agent workflow turns

`StartAsync` and `ResumeAsync` of `NativeWorkflowExecution` take the checkpoint store instead of a
`CheckpointManager`, and `Checkpoints` is removed. Stored checkpoints stay readable.

| 0.4.0 | 0.5.0 |
| --- | --- |
| `StartAsync(graph, input, NativeWorkflowExecution.Checkpoints(store))`, and the same for `ResumeAsync` | `StartAsync(graph, input, store)` |
| `Checkpoints(store, options)` | `serializerOptions: options` in each start and resume |
| A `cancellationToken` passed by position, after `observer` | `cancellationToken: token`, because `serializerOptions` now stands before it |
| `CheckpointManager.CreateJson(store)` passed to a turn | The store, with the options that you gave to `CreateJson`. Without any, compare the [defaults](../src/Gloaming.Agents/Gloaming.Agents.Workflows/README.md#serializer-options-of-checkpoints): Gloaming's are not MAF's |
| `CheckpointManager.CreateInMemory()` passed to a turn | `StartWithoutCheckpointsAsync`, or a store |
| `Checkpoints(store)` passed to MAF directly | `CheckpointManager.CreateJson(store, options)` |

**A turn whose checkpoint was not written now fails.** When the store ended a write with an
`OperationCanceledException` that wasn't your cancellation, 0.4.0 returned the events as if the turn had
succeeded. Now the turn throws `WorkflowTurnFailedException` with the store's exception inside, as for
every other failed write that MAF reports. It doesn't report one in the superstep in which an executor
[halts the workflow](../src/Gloaming.Agents/Gloaming.Agents.Workflows/README.md#when-a-turn-fails).

**A start whose input nothing handles now fails.** When a workflow starts with a request port or a
sub-workflow, 0.4.0 dropped an input of a type that the port or the start of the sub-workflow doesn't
take, and returned the events as if the turn had succeeded. Now `StartAsync` and
`StartWithoutCheckpointsAsync` throw `ArgumentException` before a checkpoint is saved. Pass an input
that [the workflow accepts](../src/Gloaming.Agents/Gloaming.Agents.Workflows/README.md#start-and-resume).
A sub-workflow that itself starts with a sub-workflow, or with an executor that has a handler for every
type and names no type that fits, never received the input: let it start with an executor that handles
your type and sends it on. Some inputs are still not checked there, such as a `PortableValue` or one for
an executor from a factory of your own; the same section lists them.

### Keys under row security

A save on a context with `AddPostgresTenantRls` now compares the key of each added or changed row with the
current tenant, on the tables that you selected with `HasRlsPolicy`. An application that writes exactly
`TenantId.Value` changes nothing, unless a row below applies. The README says
[what a save compares](../src/Gloaming.Tenancy/Gloaming.Tenancy.EntityFrameworkCore.Postgres/README.md#what-a-save-compares).

| What 0.4.0 did | What to change |
| --- | --- |
| A key that differs from the tenant's failed in PostgreSQL, with `DbUpdateException`, or with `DbUpdateConcurrencyException` for a changed row whose primary key contains it | The save throws `InvalidOperationException` and sends nothing. Write the tenant's exact text, and change code that catches the old exceptions for this case |
| Without deployed policies, or under a login that bypasses them, such as in a test, a row with another key was stored | The save refuses it. Write the tenant's key, or write other tenants' rows on a context without `AddPostgresTenantRls` and `UseRls` |
| An interceptor of yours set the key, wherever it was registered | Let it run before the comparison. Register every save capability of the context after `AddDbContext`: `AddPostgresTenantRls`, each `Add…SaveGuard`, `AddAudit<TContext>()` (it installs the audit save guard), `AddEventReactions`, and each one of your own that you add with `AddSaveCapability`. One that stands before it is enough to refuse the save. On options that you build by hand, call `UseRls` and `UseGloamingSaveCoordinator` after `AddInterceptors` |
| A trigger in the database filled in a null key | Map the property with `ValueGeneratedOnAdd`, so that the save leaves it to the database |

### A check of the save guards

`VerifySaveCapabilities()` of `Gloaming.EntityFrameworkCore` is new, and nothing calls it for you. It
throws when a context lacks a capability that its model declares, and lists every missing registration:

```csharp
IReadOnlyList<string> verified = db.VerifySaveCapabilities();
```

It checks the one instance that you call it on, for example
[in a test or at startup](../src/Gloaming.EntityFrameworkCore/README.md#verify-a-context). To make every
unguarded save of a context fail, let the context
[install the save coordinator itself](../src/Gloaming.EntityFrameworkCore/README.md#make-a-missing-registration-fail).

### Storage verification: more weak constraints

The [storage verification](../src/Gloaming.StorageVerification/README.md#what-a-verification-reports) reports
three more weak constraints. A table has one only when somebody changed it by hand or in a migration of the
application's own: neither the DDL text nor an EF mapping of Gloaming creates one. The stores work with such a
table as they did in 0.4.0, so an application that doesn't call the verification changes nothing here.

| What 0.4.0 accepted | What to change |
| --- | --- |
| On PostgreSQL, a `NOT NULL` constraint that the DDL text needs and that is `NOT VALID` | Repair the rows that have no value, then run `ALTER TABLE … VALIDATE CONSTRAINT …` |
| On PostgreSQL, a column of yours without a default whose domain is `NOT NULL`. It refuses every insert of the stores | Give the column or the domain a default, or use a type that allows null |
| On SQLite, a foreign key of the contribution table that is `DEFERRABLE INITIALLY DEFERRED` | Create a new table from the DDL text and copy the rows into it, because SQLite can't alter a key |

On SQL Server below compatibility level 110, the verification throws `InvalidOperationException`, which names the
level, instead of a `SqlException` for a syntax error. Change a `catch` that relied on it.

The login of a tenantless lane can have
[a registration](../src/Gloaming.StorageVerification/README.md#tenantless-lanes) now. Without one, nothing
changes, and `TenantRls.VerifyLaneAsync` stays.

## From 0.3.0 to 0.4.0

0.4.0 needs .NET 11, EF Core 11 and Npgsql 11. Do the [packages](#packages) and [what reaches every
family](#what-reaches-every-family) first, then the section of each family that you use.

**This page doesn't carry over rows that 0.3.0 stored,** and Gloaming doesn't promise to read them
([pre-1.0 versions](compatibility.md#pre-10-versions)). Several tables have other columns; the sections
say which. Start with empty Gloaming tables, and finish pending messages, schedules, contribution sets
and workflows on 0.3.0 before you switch.

In the tables below, a name with `…` stands for every name of that form. Where a table gives only a
new name, the arguments are the same. A `transaction` argument is a `DbTransaction`; with EF, pass
`database.Database.CurrentTransaction!.GetDbTransaction()`. Where a line says that 0.4.0
throws, fails or refuses something and names no type, the exception is `InvalidOperationException`.

### Packages

Namespaces follow the package IDs. An ID that isn't listed here stays, with its version raised.

| 0.3.0 | 0.4.0 |
| --- | --- |
| `Gloaming.Persistence.EntityFrameworkCore` | `Gloaming.Tenancy.EntityFrameworkCore` |
| `Gloaming.Persistence.EntityFrameworkCore.Postgres` | `Gloaming.Tenancy.EntityFrameworkCore.Postgres` |
| `Gloaming.Tenancy.EntityFrameworkCore.Postgres` | The same ID now holds row security. Its one method is removed ([row security](#tenant-ownership-and-row-security)) |
| `Gloaming.CommandReceipts.EntityFrameworkCore.Postgres` | `Gloaming.CommandReceipts.Postgres`. The old ID stays as an optional [mapping of the table](#command-receipts) |
| `Gloaming.EventSourcing.EntityFrameworkCore.Postgres` | `Gloaming.EventSourcing.Postgres`, and `Gloaming.EventSourcing.EntityFrameworkCore` for the projection runner |
| `Gloaming.Messaging.EntityFrameworkCore` | `Gloaming.Messaging` for the contracts. The old ID stays, with only the EF inbox handler and the workers' EF sources |
| `Gloaming.Messaging.EntityFrameworkCore.Postgres` | `Gloaming.Messaging.Postgres`. The old ID stays as an optional [mapping of the tables](#messaging-tables) |
| `Gloaming.Messaging.EntityFrameworkCore.Hosting` | `Gloaming.Messaging.Hosting` |
| `Gloaming.Messaging.Recurrence.EntityFrameworkCore.Postgres` | `Gloaming.Messaging.Postgres`, and `Gloaming.Messaging.Cronos` for cron |
| `Gloaming.Messaging.Workflows.EntityFrameworkCore` | `Gloaming.Messaging.Postgres`. The types are in the namespace `Gloaming.Messaging` |
| npm `@oxface/modular-monolith-patterns` | Removed: [copy the patterns](#modular-monolith-patterns) |

- Raising only the version of an ID that has other content now is not enough: it restores, and the
  0.3.0 calls don't compile.
- A project that used `Npgsql.EntityFrameworkCore.PostgreSQL`, `Gloaming.EntityFrameworkCore` or
  `Gloaming.Messaging.EntityFrameworkCore` only because another Gloaming package brought it may have to
  reference it directly now. The last one has `EfInboxHandler`, `AddEfOutboxConnectionSource` and
  `AddEfInboxTransactionSource`.
- Check the breaking changes of .NET 11, EF Core 11 and Npgsql 11 too. Some changes show up only at run
  time. If you reference Microsoft Agent Framework or `Microsoft.Extensions.AI.Evaluation` directly,
  check your versions against the [dependency baseline](compatibility.md#dependency-baseline) at the
  release tag.
- New in 0.4.0 and needed by no upgrade: the SQL Server and SQLite packages, `Gloaming.Messaging.Kafka`
  and `Gloaming.StorageVerification`. `Gloaming.Json` and the `Gloaming.AdoNet` packages come with the
  packages that need them.

### What reaches every family

**Classes of extension methods** are named for the type that they extend, for example
`AgentHistoryModelExtensions` is now `AgentHistoryModelBuilderExtensions`. A class that extended several
types is now several classes. Only code that names the class, instead of calling the method on its first
argument, has to change.

These compile as before and behave differently:

- **A second registration throws.** Registering the same Messaging role, workflow, command receipt
  store, event store, rebuilder or row security twice throws `InvalidOperationException`. So does a
  Gloaming registration that adds an HTTP tenant or actor resolver when an unkeyed resolver of that
  interface is already registered. 0.3.0 ignored or replaced one of the two.
- **A cancellation has your token in three cases.** After you cancelled, these throw
  `OperationCanceledException` with your token and the original exception inside, where 0.3.0 let
  the original through:
  1. A call that Gloaming makes itself to EF, a driver or a broker client, when it ends with another
     exception because of the cancellation, such as `DbUpdateException` or `SqlException`.
  2. An operation that does database work, when it ends with a cancellation of another token or with
     an exception that has a `DbException` in its chain. That includes your code that it runs as
     part of the work, such as a handler, a publisher, a reducer or a save capability.
  3. A call that gives your code a token that Gloaming made, when the failure names that token, such
     as a call of a client from `WrapChatClient`.

  A `catch` of the original type no longer matches there: catch `OperationCanceledException`. Read
  its inner exception before you repeat the call, because an unrelated database error that arrives
  after the cancellation is reported the same way, and the refusal of a save guard or an
  interceptor in a call that Gloaming makes to EF can be too. It doesn't tell that nothing
  happened either: a save, a message or a model call can have taken effect. A step that no longer
  takes your token, such as a commit or the recording of an outcome, is not cancelled: its failure
  keeps its type, such as `CommitNotConfirmedException`. A call that completes returns its result,
  and any other failure of your code is thrown as it is. The sections of the features name the
  calls.
- **A transaction that ended underneath EF is refused,** also by reads. When it was committed, rolled
  back or disposed through ADO.NET, these throw `InvalidOperationException` before any command:
  `EventHistoryReader.ReadAsync`, `InlineStateReader.ReadAsync`, and the reads of
  `EfChatHistoryProvider`, `EfCheckpointStore` and `EfConversationTranscript`. End the transaction
  through EF.
- **Automatic change detection that you turned off stays off.** Neither a guard nor a staging
  operation scans the tracker for you. Call `ChangeTracker.DetectChanges()` before your own checks
  and before you save; an edit that nobody detected is neither checked nor saved.
- **Stored JSON is admitted by one rule.** Message payloads, event payloads, audit details,
  contribution values, and the input and state of a workflow throw `JsonException` for more than 64
  nested containers, a repeated property name, a NUL or unpaired surrogate, invalid UTF-8, or a number
  that grows by more than 320 characters without its exponent, such as `1e400`. A payload over the
  store's budget, 1 MiB of UTF-8 unless you set it, throws `JsonException` from the call that stores it
  ([the rule](../src/Gloaming.Json/README.md#admission-rule)). The input and state of a workflow have no
  budget.
- **A `TimeProvider` in the container now also times** the Messaging workers and their publications.
  Register it as a singleton. With a test clock, a worker polls again only when the test advances it.
- **Npgsql 11** reports a serialization failure (40001) or a deadlock (40P01) during `SaveChanges` as
  `DbUpdateConcurrencyException`. A `catch` that takes this type for a lost race now gets them too. It
  also throws `ArgumentException` for a connection string with the `Multiplexing` keyword.

### Exception types

A `catch` of the old type still compiles and no longer matches, so search for these:

| What failed | 0.3.0 | 0.4.0 |
| --- | --- | --- |
| A stored agent checkpoint, agent history, workflow, contribution set or recurrence row can't be read | `JsonException`, `ArgumentException` or `NullReferenceException` | `InvalidDataException` |
| A retained event of the committed feed can't be parsed | `JsonException` | `InvalidDataException` |
| A projection checkpoint's stored cursor is not a cursor | `FormatException`, `JsonException` or `ArgumentException` | `InvalidDataException` |
| A workflow reply's payload doesn't fit its bound type | `JsonException` | `InvalidDataException` |
| A reply or signal names a workflow that isn't stored | `InvalidDataException` | `InvalidOperationException` |
| The snapshot that an agent session refers to is missing | `KeyNotFoundException` | `InvalidOperationException` |
| A stream isn't at your `expectedVersion`, or `InlineStateReader` finds a state row ahead of the header | `DbUpdateConcurrencyException` | `StreamVersionMismatchException`, an `InvalidOperationException`. A race lost at the save [stays a `DbUpdateException`](#event-sourcing) |
| An upcasting step of `JsonEventCodec` throws `KeyNotFoundException`, `FormatException` or `InvalidOperationException` other than `ObjectDisposedException` | The step's own exception | `EventDecodingException` with `InvalidPayload` |
| `CreateStream` or a mapping's `ToRow` returns null, a header with an incomplete key, or an event row with a blank or too long name, a schema version below 1, no payload or the wrong stream key | `ArgumentException` or a class derived from it | `InvalidOperationException` |
| A stored event row, header or time doesn't fit the others | `ArgumentException` in some cases | `InvalidDataException` or `EventHistoryException` |
| Your own `IEventHistoryReader` returns an incomplete history or a wrong order to `RebuildAsync` | `InvalidDataException` | `EventHistoryException` |
| A message, contribution, transcript entry or agent checkpoint that you pass holds invalid UTF-8 | `InvalidOperationException` | `JsonException` |
| The payload of a due intent or a contribution repeats a property name | `ArgumentException` | `JsonException` |
| An inbox intake finds no stored delivery three times | `DbUpdateConcurrencyException` | `System.Data.DBConcurrencyException` |
| A constraint, a missing grant or row security refuses a write of an outgoing message, due intent, contribution set, recurring generation, workflow or command receipt. A stored ID that one of the first four reuses counts too | `DbUpdateException` from the save | The driver's exception from the call, such as `PostgresException` |
| A workflow starts with an ID that another tenant's workflow of the same type has | `DbUpdateException` from the save | `InvalidOperationException` from `StartAsync` |
| You retain a second receipt for one key | `InvalidOperationException` from `Retain` | The driver's exception from `RetainAsync`, such as `PostgresException` |
| The commit of an outbox dispatcher's claim fails | The driver's exception | `OutboxClaimNotConfirmedException` with it as `InnerException` |
| An outbox dispatcher can't confirm the record of an outcome | `OutboxCompletionException` or `OutboxFailureAccountingException` | `OutboxOutcomeNotConfirmedException`, with that exception in `CompletionFailures` or `AccountingFailures` |
| Resolving the tenant replaced the request's principal | `HttpTenantResolutionException` | `InvalidOperationException` |
| An agent workflow or one of its executors fails, or a checkpoint can't be stored during the turn | The original exception | `WorkflowTurnFailedException` with it as `InnerException` |

A missing agent checkpoint is still `KeyNotFoundException`, and `FeedCursor.Parse` still throws
`FormatException` for text that you pass to it.

`InboxMessageConflictException` is now an `InvalidOperationException`, so an earlier `catch` or policy
branch for that type takes it.

### Save guards

Package `Gloaming.EntityFrameworkCore`. The guards of a save no longer run from your `SaveChanges`
override. They run in the [save coordinator](../src/Gloaming.EntityFrameworkCore/README.md), which each
guard's registration installs on the context's options. For each context:

1. Remove the `Validate…Changes` calls and their `Async` forms from its `SaveChanges` overrides. They
   are gone.
2. Register the guard of each feature that its model declares, in every composition that registers
   the context. The type argument is the context type itself.

| 0.3.0 | 0.4.0 |
| --- | --- |
| `ValidateTenantChanges`, `AddTenantOwnershipValidation<TContext, TKey>(selector)` | `AddTenantOwnershipSaveGuard<TContext>()`. It reads the tenant from the member that the ownership filter reads |
| `ValidateAuditChanges`, `AddAuditValidation<TContext>()` | `AddAuditSaveGuard<TContext>()` |
| `ValidateAgentHistoryChanges(partition)`, `ValidateAgentCheckpointsChanges(partition)`, `ValidateConversationTranscriptChanges(partition)` | One `AddPartitionedRecordsSaveGuard<TContext>(db => db.PartitionKey)` for all three |
| `ValidateOutboxChanges`, `ValidateInboxChanges`, `ValidateDueIntentChanges`, `ValidateContributionChanges`, `ValidateRecurrenceChanges`, `ValidateWorkflowChanges`, `ValidateCommandReceiptChanges`, and `AddOutboxValidation`, `AddInboxValidation`, `AddWorkflowValidation` | Remove. These stores write on your transaction and take no part in a save |
| `ValidateEventStreamChanges`, `AddEventStreamValidation` | Remove. No guard replaces them ([event sourcing](#event-sourcing)) |
| `ConfigureGloamingCapabilities<TContext>(provider)` | Remove it from `AddDbContext`: a guard's registration does it. For options that you build by hand, `UseGloamingSaveCoordinator<TContext>(provider)` |
| `RequireGloamingCapability(key)` | `HasSaveCapability(key, registration)`, where `registration` is the name of your registration method, for the error message. On an `IMutableModel` it is `SetSaveCapability(key, registration)` |
| `TryAddGloamingCapability<TContext>(key, phase, execute, executeAsync)` | `AddSaveCapability<TContext, TCapability>(lifetime)`, with a class that implements `ISaveCapability<TContext>`. A second class with the same key is no longer ignored: the save fails |
| `CapabilityPhase` | `SaveCapabilityPhase` |

```csharp
services.AddDbContext<OrdersDbContext>(options => options.UseNpgsql(connection));
services.AddTenantOwnershipSaveGuard<OrdersDbContext>();
services.AddAuditSaveGuard<OrdersDbContext>();
services.AddPartitionedRecordsSaveGuard<OrdersDbContext>(db => db.RequiredOrganizationKey);
```

Call `AddPartitionedRecordsSaveGuard` once for each context: a second call throws. Registering the same
save capability class again with another lifetime throws too.

What the compiler doesn't tell you:

- **Your own checks in the override now run before the guards,** not between them.
- **Register the guards after `AddDbContext`** if the context has interceptors that add or edit rows.
  Otherwise such a row is saved unchecked.
- **Once one guard is registered, a missing one fails the save** and the message names the
  registration. **With none registered, nothing is checked and nothing tells you.** The same goes for
  [options built by hand](../src/Gloaming.EntityFrameworkCore/README.md#options-that-you-build-yourself)
  without `UseGloamingSaveCoordinator`, such as those of a test or of a context on another context's
  connection. So let each context
  [install the save coordinator itself](../src/Gloaming.EntityFrameworkCore/README.md#make-a-missing-registration-fail):
  a save without its guards then fails, wherever the options were built.
- **A save from inside a capability or a reaction fails,** on the context being saved, and so
  does every later save of it. Continue with a fresh context. After any other failure of a guard the
  same context can save again. With event reactions, take a fresh scope after any failure: the events
  are gone, and after a failed write nothing tells you.
- **Catch `OperationCanceledException` for a cancelled save whose own capability fails.** When an
  `ISaveCapability<TContext>` or an event reaction of yours ends with a cancellation of another
  token or a failure of the database after you cancelled, that is the inner exception. 0.3.0 threw
  it as it was. EF has written nothing by then, but what your capabilities did stays done.

The database doesn't change. The next migration rewrites some `Gloaming:` annotations in the model
snapshot, without an operation.

### Tenant context

| 0.3.0 | 0.4.0 |
| --- | --- |
| `TenantContextRequirements.RequireTenant(context)` | `context.RequireTenant()`. Code that already calls it this way stays the same. On a null context it throws `NullReferenceException`, not `ArgumentNullException` |

### Tenant ownership and row security

| 0.3.0 | 0.4.0 |
| --- | --- |
| `HasTenantOwnership(owner, tenant, filterName)` | The same; `filterName` is optional |
| `AddPostgresTenantRowSecurity<TContext>()` | `AddPostgresTenantRls<TContext>()` |
| `UseRls<TContext>(provider)` in `AddDbContext` | Remove it: the registration does it. It stays for options that you build by hand |
| `var builder = options.UseRls<TContext>(provider);` on a `DbContextOptionsBuilder<TContext>` | The result is now typed. If you later assign an untyped builder, declare `DbContextOptionsBuilder builder`. To keep the old type in a longer expression, call `((DbContextOptionsBuilder)options).UseRls<TContext>(provider)` |
| `var install = options.UseRls<TContext>;` on a `DbContextOptionsBuilder<TContext>` | Give the method group a delegate type, such as `Func<IServiceProvider, DbContextOptionsBuilder> install = options.UseRls<TContext>;`. For the static method group, use `Func<DbContextOptionsBuilder, IServiceProvider, DbContextOptionsBuilder>` |
| `WithRls(settingName)` on each entity | `HasRls()` on each entity, and `modelBuilder.HasRlsSetting(settingName)` once |
| `HasTenantOwnership` and `WithRls` on the entity that a mapping call of command receipts or Messaging returned | These calls return the `ModelBuilder` now. Take the entity by its name and call `HasRlsPolicy(property)` instead of `HasRls()` ([receipts](../src/Gloaming.CommandReceipts/Gloaming.CommandReceipts.EntityFrameworkCore.Postgres/README.md#row-security), [Messaging](../src/Gloaming.Messaging/Gloaming.Messaging.EntityFrameworkCore.Postgres/README.md#row-security)) |
| `EnableTenantRowSecurity`, `DisableTenantRowSecurity` in a migration | Remove the calls, also from migrations that were applied; `TenantRls.ApplyAsync` deploys the policies |
| `EstablishTenantDatabaseContextAsync` | Remove it where row security covers the context: beginning the transaction sets the tenant. Elsewhere run `SELECT pg_catalog.set_config(setting, tenant, true)` with parameters on your own transaction |

- **Give each context type its own model.** In 0.3.0, with `UseModel` or a shared model cache key, an
  unrelated context type could read the tenant of the context that built the ownership filter. A query
  through that filter can now throw `InvalidOperationException` or `InvalidCastException`, depending on
  which type queried first
  ([the rule](../src/Gloaming.Tenancy/Gloaming.Tenancy.EntityFrameworkCore/README.md#one-model-for-one-context-type)).

**Database.** Policies no longer come from migrations. After every migration, deploy the policies on
the login that owns the tables, then verify them on the login that the application runs with. Build
the options by hand, without `UseRls`: a context from the container fails with
`Tenant context has not been initialized.` `runtime` is an open connection of the login that the
application runs with, without a transaction.

```csharp
await migrations.Database.MigrateAsync(cancellationToken);
await TenantRls.ApplyAsync(migrations, cancellationToken);
await using var runtime = await runtimeDataSource.OpenConnectionAsync(cancellationToken);
await TenantRls.VerifyAsync(migrations, runtime, cancellationToken);
```

- `ApplyAsync` replaces a policy named `gloaming_tenant`, the name that the 0.3.0 migrations gave it.
- **Without `ApplyAsync` a new database has no policies, and only the verification notices.**
- `VerifyAsync` is new. It refuses a runtime login that holds `TRUNCATE`, `REFERENCES` or `TRIGGER`, for
  example through `GRANT ALL`, and tables that are partitioned or inherit
  ([verify the deployment](../src/Gloaming.Tenancy/Gloaming.Tenancy.EntityFrameworkCore.Postgres/README.md#verify-the-deployment)).
- A schema, table or policy column whose name is longer than 63 bytes throws `ArgumentException`.
- **Catch `OperationCanceledException` for a cancelled `BeginTransactionAsync`** of a context with
  row security. When setting the tenant fails after you cancelled, the exception of PostgreSQL is
  the inner one. 0.3.0 threw it as it was.

### HTTP tenancy

| 0.3.0 | 0.4.0 |
| --- | --- |
| `UseTenantSubdomainHosts(baseDomain)` returned nothing | It returns the options |
| `TenantContextMiddleware` | It isn't public: add it with `UseHttpTenantContext()` |
| The holder and the resolver registered by hand | Use `AddHttpTenantContext<TResolver>()`, `AddRouteTenancy<TResolver>(…)` or `AddSubdomainTenancy<TResolver>(…)` in place of both. To register a scoped `IHttpTenantContextResolver` yourself, call `AddHttpTenantContext()` and register the resolver once. Without HTTP use `AddTenantContext()` |

- **Pipeline order is checked.** `UseRouting()`, `UseExceptionHandler()` or
  `UseStatusCodePagesWithReExecute()` after `UseHttpTenantContext()` fails the requests that it routes.
- **Subdomain candidates are lower-case ASCII.** 0.3.0 preserved the case of accepted labels and could
  reject an internationalized host. Compare the candidate with stored labels in lower case, using the
  `xn--` form for internationalized labels.
- **An endpoint with `ShortCircuit()` or from `MapShortCircuit()` needs `AllowTenantless()`,** unless
  your default requirement is `TenantlessAllowed`.
- **An error page that runs the pipeline again keeps the first tenant,** and the resolver isn't called
  again. An error endpoint that needs a tenant throws `TenantRequiredException` after a tenantless
  first pass, so declare `AllowTenantless()` on it.
- `UseHttpTenantContext()` fails when the pipeline is built if no registration was made.

### Actor identity

| 0.3.0 | 0.4.0 |
| --- | --- |
| `RequireIdentifiedActor()` returns `Actor` | It returns `IdentifiedActor`, whose `Id` is never null: drop the `!`. For an `Actor`, read `ActorContext.Actor` |
| `ActorContextRequirements.RequireIdentifiedActor(context)` | `context.RequireIdentifiedActor()`, with the return type of the row above. Code that already calls it this way changes only for that type. On a null context it throws `NullReferenceException`, not `ArgumentNullException` |
| `AddHttpActorContext<TResolver>(innerEvaluatorFactory)` | `AddHttpActorContext<TResolver>()`, then register [your own evaluator](../src/Gloaming.ActorIdentity/Gloaming.ActorIdentity.AspNetCore/README.md#your-own-policy-evaluator) in an `ActorContextPolicyEvaluator` |
| `ActorContextMiddleware` | It isn't public: add it with `UseHttpActorContext()` |

Remove any separate unkeyed registration of `IHttpActorContextResolver` before calling
`AddHttpActorContext<TResolver>()`.

A missing resolver now fails the first request that needs it, not every request.

### Auditing

| 0.3.0 | 0.4.0 |
| --- | --- |
| `new AuditEntry(…, subjectKey, outcome, schemaVersion, details, reasonCode, tenantKey)` | `new AuditEntry(…, subjectKey, schemaVersion, details, outcome, reasonCode, tenantKey)`. `outcome` is optional, `"accepted"` unless you pass it |
| `var map = model.ConfigureAudit;` where you need a `Func` | Write `Func<string, string, EntityTypeBuilder<AuditRecord>> map = model.ConfigureAudit;`. With `table` optional, `var` infers a different delegate type |

- `source`, `action`, `subjectType`, `subjectKey`, `outcome`, `reasonCode` and `tenantKey` are at most
  256 UTF-16 code units, without NUL or an unpaired surrogate. The constructor throws
  `ArgumentException` for others.
- Details over 1 MiB throw `JsonException` when you stage the entry;
  `new EfAudit<TContext>(db, maxDetailsBytes)` sets another budget.
- **The guard no longer checks the contents of an added audit against the staged entry.** A change before
  the save is stored, and the guard also accepts a row you add yourself without staging it. Use `Stage`
  for every entry and keep the staged row unchanged until the save.

**Database.** The primary key changes from `PK_<table>` to `pk_<table>` and the index from
`ix_audit_subject_timeline` to `ix_<table>_subject_timeline`. Update references to these names
and add a migration for each context that maps the table. Shorten the table name if it exceeds
43 UTF-8 bytes on PostgreSQL, 108 on SQL Server or 32,747 on SQLite. The mapping counts bytes
even on SQL Server, where the database counts characters.

### Agents and conversations

The three stores save their row on a context of their own, on your connection and in your
transaction. So each takes a context factory. This call replaces `AddDbContext` and registers the
context too; keep the factory scoped, and don't use a pooled one:

```csharp
services.AddDbContextFactory<DocumentsDbContext>(
    options => options.UseNpgsql(connection), ServiceLifetime.Scoped);
```

| 0.3.0 | 0.4.0 |
| --- | --- |
| `new EfChatHistoryProvider<TContext>(db, partitionKey, …)` | `new EfChatHistoryProvider<TContext>(db, contexts, partitionKey, …)`, with `IDbContextFactory<TContext> contexts` |
| `new EfCheckpointStore<TContext>(db, partitionKey, conversationKey, token)` | `new EfCheckpointStore<TContext>(db, contexts, partitionKey, conversationKey, cancellationToken: token)`. Name the token |
| `new EfConversationTranscript<TContext>(db, partitionKey, conversationKey)` | `new EfConversationTranscript<TContext>(db, contexts, partitionKey, conversationKey)` |
| `EfChatHistoryProvider<TContext>.HistoryState` | Internal. Read `sessionKey` and `head` from the serialized session's JSON, in `stateBag` under the provider's `StateKeys`. `head` is missing until a snapshot is stored. Don't read the state from `session.StateBag` with a type of your own: the next run can then start with an empty history |
| `observe: workflowEvent => …` of `StartAsync` and `ResumeAsync` | `observer:`, an object that implements `IWorkflowEventObserver` |

- **A write saves only its own row.** 0.3.0 saved everything that your context tracked. Call
  `SaveChangesAsync` for your own changes.
- **A history snapshot or a checkpoint written without a transaction is stored at once.** 0.3.0 threw,
  and the transcript still does.
- **A write throws while an event reaction of the operation is pending.** Save your context first.
- **A turn's own exception wins** over one from cancelling or disposing the run.
- **Cancellation during disposal can replace a successful result.** If you cancel while the run is being
  disposed, `StartAsync` or `ResumeAsync` can throw `OperationCanceledException` after the turn has done
  its work. Check the outcome before repeating it.
- **Catch `OperationCanceledException` for a cancelled turn with checkpoints or history write.**
  When an executor, a tool, the checkpoint store or your `IChatReducer` ends with a cancellation of
  another token or a failure of the database after you cancelled, that is inside the exception that
  you catch, which has your token. For a failure of the database that the workflow reports, the
  inner exception is `WorkflowTurnFailedException` with the original in it. 0.3.0 threw these
  without your cancellation around them. Tools, models and a write without a transaction can have
  taken effect by then.
- **An input type that the workflow doesn't accept throws `ArgumentException`** before a handler runs.
- **Sizes are bounded.** A history snapshot or a checkpoint over 8 MiB throws
  `AgentHistorySnapshotTooLargeException` or `AgentCheckpointTooLargeException`, and a transcript entry
  over 1 MiB throws `JsonException`. Each constructor has a parameter for its limit. Invalid UTF-8 in an
  entry or a checkpoint throws `JsonException` too. When a workflow's turn writes the checkpoint, these
  are the `InnerException` of a `WorkflowTurnFailedException`.
- **Partition, conversation, agent and session keys** must be nonblank and at most 200 UTF-16
  code units long, with no character below U+0020, no unpaired surrogate and no trailing space.
  An invalid key supplied for a read or write throws `ArgumentException`. If you keep rows,
  check their keys before upgrading. On SQL Server a valid key can still match a stored key
  with trailing spaces. Resolve any collisions before renaming keys.

**Database.** Add a migration for each context that maps one of the three tables, and update raw SQL,
grants and policies that name a column, a key or an index:

- The columns have names in `snake_case`, and every ID and key that is text is bounded to 200 characters.
- History snapshots and checkpoints have a new required column, `recorded_at`, with the time when the row
  was written. The migration that EF scaffolds gives the rows that you keep the earliest time, which
  Npgsql writes as `-infinity`, and on PostgreSQL and SQL Server leaves that default on the column. Set
  another value in the migration if you read the column, for example to delete old rows.
- The primary keys are named `pk_<table>` and the unique indexes `ix_<table>_sequence`. By default these
  are `pk_agent_history`, `pk_agent_checkpoints`, `pk_conversation_entries`,
  `ix_agent_checkpoints_sequence` and `ix_conversation_entries_sequence`. Shorten history table
  names over 60 UTF-8 bytes on PostgreSQL, 125 on SQL Server or 32,764 on SQLite. For checkpoint
  and transcript tables the limits are 51, 116 and 32,755 UTF-8 bytes respectively. The mappings
  count bytes even on SQL Server, where the database counts characters.

### Evaluations

| 0.3.0 | 0.4.0 |
| --- | --- |
| `new EvaluationTarget<TInput, TOutput>(id, version, kind, execute, metadata)` | Implement `IEvaluationTarget<TInput, TOutput>`. Move the delegate to `ExecuteAsync` and return an empty dictionary for `Metadata` when you have none |
| `new EvaluationCheck<TInput, TOutput>(id, version, metricNames, evaluate, isJudge)` | Implement `IEvaluationCheck<TInput, TOutput>`. Move the delegate to `EvaluateAsync`, rename `MetricNames` to `EvaluationMetricNames` and return `false` for `IsJudge` if you omitted it |
| `RunAsync(suite, targets, options, token)` | `RunAsync(suite, targets, options, cancellationToken: token)` |

`EvaluationCase.Tags` is empty instead of null when you pass none.

`EvaluationRunOptions` is a record now. Where two different instances must count as different keys, use
reference equality.

Catch `OperationCanceledException`, not `TaskCanceledException`, for a call of a client from
`WrapChatClient` that you cancel. When your client reports the token that the wrapper made for it,
you get an exception with your token and the client's inside. 0.3.0 threw the client's. Any other
exception of your client still reaches you as it is.

### Event reactions

| 0.3.0 | 0.4.0 |
| --- | --- |
| `CollectSources((provider, db) => …)` | `CollectSources<TSource>()`, with a class that implements `IPendingEventSource` |
| `AddReaction<TEvent, THandler>(factory)` | Register the reaction in the container with your factory, and call `AddReaction<TEvent, TReaction>()` |
| `Dispatch(() => …)`, `DispatchAsync(() => …)` | The same methods with an `IPendingEventSource` |
| `ConfigureEventReactions()` in a context's model | `HasEventReactions()` |
| Named arguments `fact:` of `Handle`, `HandleAsync` and `Raise`, and `handler:` of `EventReactionRegistry.Add` | `eventData:` and `reaction:` |

- **Save the context that the operation's scope provides,** registered with a scoped `AddDbContext`. A
  save on a context from a pool or a singleton factory
  [throws](../src/Gloaming.EventReactions/Gloaming.EventReactions.EntityFrameworkCore/README.md#one-instance-of-the-context).
- **`IEventSink.Raise` throws** when the model lacks `HasEventReactions()`.
- **The same event and reaction added twice throws.**

### Event sourcing

| 0.3.0 | 0.4.0 |
| --- | --- |
| `IEventStore`, `IAggregateRebuilder`, `EventAppendResult`, `AggregateRebuildResult` in `Gloaming.EventSourcing.EntityFrameworkCore` | The namespace and package `Gloaming.EventSourcing` |
| `AddEventStore<TAggregate, TStore, TRebuilder>()` | `AddEventStore<TAggregate, TStore>()` and `AddAggregateRebuilder<TAggregate, TRebuilder>()` |
| `EventStore` with `ConfigureInlineState(mapping)` in the constructor | Derive from `InlineStateEventStore`, with the state row as fifth type argument, and pass the mapping to its constructor before the `TimeProvider` |
| `EventStore` without inline state | The same class; implement `LoadAggregateAsync`, which is abstract now |
| `ConfigureRequiredInlineState` | Remove. The mapping of the state row stays |
| `IInlineStateRecord.StreamId` | Removed from the interface. Keep the property on your row as its key |
| `RegenerateAsync(id, options, progress, token)` | `RegenerateAsync(id, options, token)`. `AggregateRegenerationProgress` and `AggregateRegenerationPhase` are removed |
| `AggregateRegenerationStatus.Cancelled`, `.Failed`, `.Indeterminate` | Removed: catch `OperationCanceledException`, the failure itself, or `CommitNotConfirmedException` |
| `AggregateRegenerationResult.Error` | `CleanupFailure`, a failure after the outcome was decided |
| `EventHistoryException.Failure`, `EventDecodingException.Failure` | `Reason` |
| Named argument `@event:` of `JsonEventCodec.Serialize` | `eventData:` |

- **Add a `catch` for `StreamVersionMismatchException`, don't replace yours.** A race for a stream that
  is lost at the save is still a `DbUpdateException` ([classifying a lost
  race](../src/Gloaming.EventSourcing/Gloaming.EventSourcing.EntityFrameworkCore/README.md#classifying-a-lost-race)).
- **Nothing checks what your own code does to these rows.** Gloaming no longer refuses a save in which
  you changed a header, an event or a state row through EF.
- **`RebuildAsync` saves the repair itself.** Drop your `SaveChangesAsync`, call it in a transaction and
  on a context that tracks nothing, and move a `catch` for the save around the call.
- **`RegenerateAsync` needs a closed connection,** and throws `InvalidOperationException` when the
  context that it gets from its scope has an open one.
- **An inline state row with an owned type is refused,** because later appends don't save it. Map it with
  `ComplexProperty`, then [regenerate the
  streams](../src/Gloaming.EventSourcing/docs/maintenance.md#regenerate-one-stream), whose stored state
  can be old. `ToRow` leaves the row's navigations empty and sets a reference's foreign key property.
- **A clock behind the stream no longer throws.** The append records the header's `UpdatedAt`, so read the
  time of an append from `EventAppendResult.RecordedAt`, not from your clock.
- **A new stream needs a clock at 1970-01-01 UTC or later,** because event IDs carry the time. With an
  earlier one the append throws `InvalidOperationException`, so start a test clock at 1970 or later.
- **To raise the event payload limit,** set `EventSourcingStorageOptions.MaxPayloadBytes`.
- **A regeneration that returns `Conflict` no longer carries the exception that caused it.**
- **Catch `OperationCanceledException` for a cancelled load or rebuild.** When your
  `LoadAggregateAsync` or your `IEventHistoryReader` ends with a cancellation of another token or a
  failure of the database after you cancelled, that is the inner exception. 0.3.0 threw it as it
  was.
- **Two different `ConfigureEventSourcingStorage` calls in one model throw.**

**Database.** The check constraints have new names, `ck_<table>_version` on the streams table and
`ck_<table>_stream_version` and `ck_<table>_schema_version` on the events table. Add a migration for
each context that maps them.

#### The committed event feed

The feed types are in `Gloaming.EventSourcing`, `PostgresEventFeed` is in
`Gloaming.EventSourcing.Postgres`, and the runner for EF is in
`Gloaming.EventSourcing.EntityFrameworkCore`.

| 0.3.0 | 0.4.0 |
| --- | --- |
| `EventFeedInstallation.Create(location, sources)` | `PostgresEventFeedSchema.CreateFeedSql(location, sources)` |
| `new EventFeedSource(name, schema, table, streamKeyColumns, versionColumn, eventKeyColumns)` | `new EventFeedSource(name, schema, table, columns, streamKeyColumns, versionColumn, eventKeyColumns)`. `columns` lists every column to copy, as `EventFeedColumn(name, type)` with an `EventFeedColumnType` |
| `new PostgresEventFeed<TContext>(scopes, location)` | `new PostgresEventFeed(location)` |
| `feed.ReadAsync(after, limits, token)` | `feed.ReadAsync(connection, transaction, after, limits, token)` on your open connection; `transaction` can be null |
| `feed.ProjectNextAsync(generation, limits, token)` | `new ProjectionRunner<TContext>(scopes, feed).ProjectNextAsync(generation, projection, limits, token)` |
| `feed.ActivateAsync(name, generation, expected, token)` | `ActivateAsync` of the runner, with the same arguments |
| `new ProjectionGeneration<TContext>(name, generation, definitionId, apply)` | `new ProjectionGeneration(name, generation, definitionId)`, and a class that implements `IProjection<TContext>` in place of `apply` |
| `ProjectionResult`, `ProjectionStatus` | `ProjectionTurnResult` with `ProjectionTurnStatus`, and `ActivationResult` with `ActivationStatus` |
| `ProjectionStatus.Failed` with `Error`, `.Cancelled`, `.Indeterminate` | Thrown: the failure itself, `OperationCanceledException` or `CommitNotConfirmedException`. `CleanupFailure` holds a failure that came after the outcome |

- **An event holds only the columns that you declare,** in one form on every database. 0.3.0 copied the
  whole row, so declare each column that a projection reads.
- **Declare one to 32 columns,** including the keys and version. Check projections that read timestamps as
  text. A `Timestamp` column is written in UTC with six fractional digits.
- **`FeedLimits` now accepts byte limits above 16 MiB.** Set `maxPayloadBytes` high enough for the
  largest captured envelope, including its other columns and PostgreSQL's JSON formatting. If the
  first event exceeds that limit, the read still throws `FeedEventTooLargeException` without
  advancing the cursor.
- **A turn no longer checks the rows that it wrote.** Projection logins need no `SELECT` on them.
- **The feed's own commands take the connection string's `Command Timeout`,** not EF's.
- **Catch `OperationCanceledException`, not `PostgresException` or `NpgsqlException`,** for a read, a turn or
  an activation that you cancel. An error of PostgreSQL that arrives after you cancelled is the inner
  exception. 0.3.0 threw it from a read, and returned it as `Failed` from the other two.

**Database.** The feed's tables, functions and triggers are different, and nothing alters an installed
feed. Where the feed has a schema of its own, `DROP SCHEMA … CASCADE` removes it with its triggers on
your source tables. Create the schema again, run the new script in the same migration, and run your
grants again. The column `definition` of `projection_checkpoints` is now `definition_id`: update raw SQL
and grants that name it. Every projection generation starts from the beginning.

### Command receipts

The store runs on your transaction and no longer needs EF. The key, content and conflict types are in
the namespace `Gloaming.CommandReceipts`.

| 0.3.0 | 0.4.0 |
| --- | --- |
| `new PostgresCommandReceipts<TContext>(db)` | `new PostgresCommandReceipts(schema, table)` |
| `AddPostgresCommandReceipts<TContext>()` | `AddPostgresCommandReceipts<TContext>(schema, table)`, optional. It registers a `CommandReceiptStore` under the key `typeof(TContext)` |
| `var attempt = await receipts.AcquireAsync(key, input, token)` | `var stored = await receipts.AcquireAsync(transaction, key, input, token)`. It returns the stored content, or null for a new command |
| `CommandReceiptAttempt`: `attempt.Result`, `attempt.Retain(result)` | `stored`, and `await receipts.RetainAsync(transaction, key, input, result, token)` |
| `ConfigureCommandReceipts(schema, table)` | `ConfigurePostgresCommandReceiptTable(schema, table)` from the mapping package, or your own SQL migration with the text of `CreateTableSql()` of the store |
| `CommandReceiptRecord` | Removed. Read the table with SQL |
| `new CommandReceiptConflictException()` | It takes the `CommandReceiptKey`, and has a `Key` |

- **`RetainAsync` inserts at once,** not at the next save. Commit only when every write succeeded.
- **No EF query filter applies.** Grants and row security do; a mapped table takes its policy
  [another way](#tenant-ownership-and-row-security).
- **Commands take the connection string's `Command Timeout`,** not the EF context's.
- **Catch `OperationCanceledException`, not `PostgresException` or `NpgsqlException`,** for an
  `AcquireAsync` that you cancel. An error of PostgreSQL that arrives after you cancelled is the inner
  exception. 0.3.0 threw it as it was.
- **Input and result** are well-formed text without NUL and at most 1 MiB of UTF-8, unless you set
  `maxTextBytes`; others throw `ArgumentException`. Pass a digest of a larger input and a reference to a
  larger result. A scope or operation that ends with a space throws it too.

**Database.** If you remove `ConfigureCommandReceipts` and map nothing in its place, the next migration
drops the table. With the new mapping, a migration renames the primary key, and the check
`ck_command_receipt_format` is now `ck_command_receipt_format_version`. The column names are fixed: the
scope column is `scope_key`, also where your 0.3.0 mapping renamed it. Update raw SQL, grants and
policies that name it.

The table has a new required column, `retained_at`: the database's time when the receipt was inserted.
Before running the new version, scaffold and apply the migration for
`ConfigurePostgresCommandReceiptTable`. If you maintain the table with SQL, use `ALTER TABLE` on your
receipt table with
`ADD COLUMN retained_at timestamp with time zone NOT NULL DEFAULT clock_timestamp()`, the column
definition from `PostgresCommandReceipts.CreateTableSql()`. Either way, PostgreSQL rewrites the table and
gives each existing receipt the database time when it rewrites that row. Dropping the table and running
the full creation script instead loses all receipts and ends duplicate protection for their keys.

### Messaging: outbox and inbox

The contracts are in `Gloaming.Messaging`, and `Gloaming.Messaging.Postgres` implements them with SQL on
your transaction or connection. Name each table once:

```csharp
var outbox = new StorageTable("orders", "outbox_messages");
var inbox = new StorageTable("orders", "inbox_messages");
```

| 0.3.0 | 0.4.0 |
| --- | --- |
| `AddPostgresOutbox<TContext>()`, `AddPostgresOutboxDeadLetters<TContext>()` | The same methods with `(outbox)` |
| `AddPostgresInbox<TContext>()`, `AddPostgresInboxDeadLetters<TContext>()` | The same methods with `(inbox)` |
| `AddPostgresOutboxDispatcher<TContext, TPublisher>(options)` | `AddPostgresOutboxDispatcher<TContext, TPublisher>(outbox, options)` |
| `new OutboxDispatchOptions(lease, retryDelay)` | `new OutboxDispatchOptions { LeaseDuration = …, RetryDelay = … }` |
| `OutboxDispatchOptions.RouteKeys = keys` | `Routes = new OutboxRoutes.Only(keys)`, which refuses an empty list itself. Instead of null, leave `Routes` unset: it is `new OutboxRoutes.Every()` |
| `AddPostgresInboxProcessor<TContext>(new InboxProcessingOptions(retryDelay))` | `AddPostgresInboxProcessor<TContext>(inbox, retryDelay)` |
| `new PostgresOutboxDispatcher<TContext>(db, publisher, options, logger, failurePolicy)` | `new PostgresOutboxDispatcher<TContext>(outbox, publisher, options, failurePolicy, logger)` |
| `new EfOutbox<TContext>(db)` | `new PostgresOutbox<TContext>(outbox)` |
| `outbox.Enqueue(message)` | `await outbox.EnqueueAsync(transaction, message, token)` |
| `inbox.ReceiveAsync(subscription, message, token)` | `inbox.ReceiveAsync(transaction, subscription, message, token)` |
| `dispatcher.DispatchNextAsync(token)` | `dispatcher.DispatchAsync(connection, 1, token)`, with `connection = await db.OpenDispatchConnectionAsync(token)` |
| `OutboxDispatchResult`, an enum | A record of counts. For `NoWork` test `Claimed: 0`, for `Published` `Published: 1`, and for `ClaimLost` `ClaimsLost: 1`. `FailuresRecorded: 1` is a failed publication, which 0.3.0 threw |
| `processor.ProcessNextAsync(subscription, token)` | `processor.ProcessAsync(transaction, subscription, handler, 1, token)` |
| `InboxProcessingResult`, an enum | A record of counts. For `NoWork` test `Outcomes: 0`, and for `Processed` `Processed: 1`. `FailuresRecorded: 1` is a failed delivery, which 0.3.0 threw |
| `IInboxHandler<TContext>.HandleAsync(message, token)` that saved the context | Derive from `EfInboxHandler<TContext>` and override `HandleAsync(message, transaction, token)`. The base class saves, and from its second call on clears the change tracker first, so use a fresh scope for each step |
| `IInboxHandler<TContext>` without EF | `HandleAsync(delivery, token)`, with `delivery.Message` and `delivery.Transaction` |
| `InboxFailureDecision`, `OutboxFailureDecision`, which `Decide` of a failure policy returns | `FailureDecision`, with the same `RetryAfter` and `DeadLetter` |
| `AddInboxFailurePolicy<TContext, TPolicy>(subscription)` | `AddInboxFailurePolicy<TContext, TPolicy>()`: one policy for the store, which reads `InboxFailure.SubscriptionKey` |
| `AddOutboxWorker<TContext>(new OutboxWorkerOptions(…))` | `AddEfOutboxConnectionSource<TContext>()` and `AddOutboxWorker<TContext>(new WorkerPollingOptions())` |
| `AddInboxWorker<TContext>(subscription, new InboxWorkerOptions(…))` | `AddEfInboxTransactionSource<TContext>()` and `AddInboxWorker<TContext>(subscription, new WorkerPollingOptions())` |
| `new InboxDeadLetterQuery(PageSize: 25)`, `new OutboxDeadLetterQuery(PageSize: 25)` | `new DeadLetterQuery { PageSize = 25 }`, with `FailureCode` and `After` as properties too |
| `InboxDeadLetterPage`, `OutboxDeadLetterPage` | `DeadLetterPage<InboxDeadLetter>`, `DeadLetterPage<OutboxDeadLetter>` |
| `ListAsync(…)`, `GetAsync(…)` of the dead letters | The same methods with the transaction first |
| `RetryAsync(…)` of the dead letters | `RedriveAsync(transaction, …)`, which you commit |
| `InboxRetryResult`, `OutboxRetryResult` with `Retried` | `DeadLetterRedriveResult` with `Redriven` |
| `db.ReadPostgresOutboxBacklogAsync(route)` | `PostgresOutboxDiagnostics.ReadBacklogAsync(transaction, outbox, route)` |
| `db.DeleteCompletedPostgresOutboxBatchAsync(…)` | `PostgresOutboxRetention.DeleteDispatchedBatchAsync(transaction, outbox, …)`; a named argument `completedBefore:` is `dispatchedBefore:` |
| `db.DeleteProcessedPostgresInboxBatchAsync(…)` | `PostgresInboxRetention.DeleteProcessedBatchAsync(transaction, inbox, …)` |
| `OutboxMessageRecord`, `InboxMessageRecord` | Removed. Read the tables with SQL |

`WorkerPollingOptions` has the members `IdleDelay` and `FailureDelay`, 100 milliseconds and one second
unless you set them. `AddInboxHandler`, `AddInboxFailurePolicy` and `AddOutboxFailurePolicy` are in
`Gloaming.Messaging`, so only the host that runs a worker references `Gloaming.Messaging.Hosting`.

What the compiler doesn't tell you:

- **Dispatch needs an open connection with no transaction.** The dispatcher begins and commits its own
  transactions. For a PostgreSQL inbox step, begin a `ReadCommitted` transaction yourself. Commit it
  whenever `ProcessAsync` returns, even with recorded failures, and roll it back if the call throws.
- **Configuration that you bind to `OutboxDispatchOptions` no longer sets the routes.** A `RouteKeys` key is
  ignored, and the dispatcher then claims every route. Read the keys yourself and pass them to
  `new OutboxRoutes.Only(keys)`.
  To find a key that is left over, bind with `ErrorOnUnknownConfiguration`, which makes it throw.
- **A row is written when the call returns,** not at `SaveChangesAsync`. A transaction that you commit
  without a save keeps it, and after a call that threw you roll back.
- **No EF query filter, tenant ownership or EF command timeout applies.** Restrict rows with grants and
  row security, and set `Command Timeout` in the connection string.
- **EF transaction interceptors don't run for the dispatcher.** `OpenDispatchConnectionAsync` runs the
  connection interceptors. It and the EF inbox source throw when the context's connection is already
  open.
- **A recorded failure is returned, not thrown,** in `FailuresRecorded` of a dispatch and of a
  processing step. A loop of your own checks the result, and logs what is still thrown. With a retry
  delay of zero the message is tried again at once.
- **`ClaimsLost` counts messages that another dispatcher has claimed.** A publication that ends after
  its lease, with no other claim, counts in `Published` or `FailuresRecorded`.
- **The publisher's token is cancelled after three quarters of the lease,** and that is recorded as a
  failure with a `TimeoutException`. Give a slow transport a longer lease.
- **A lease is at most 30 days,** `MessagingStorageRules.MaxLeaseDuration`. A longer
  `LeaseDuration` throws `ArgumentOutOfRangeException` when you register the dispatcher or construct
  it, so shorten it.
- **Catch `OperationCanceledException`, not `TaskCanceledException`,** for a dispatch or a processing step
  that you cancel. 0.3.0 threw the exception of your publisher or handler as it was. When that is a
  cancellation of another token, such as the `TaskCanceledException` of an `HttpClient` in a publisher, it
  is now the inner exception, and the exception you catch has your token.
- **Catch it also in place of `PostgresException` and `NpgsqlException`,** for any call of the stores that you
  cancel. An error of PostgreSQL that arrives after you cancelled is the inner exception; 0.3.0 threw it as
  it was. This holds for due intents, contribution sets, recurrence and workflows too.
- **Cancelling after the publisher or handler has returned no longer stops the recording** of the
  outcome. A shutdown waits for it.
- **A worker no longer stops the host** when it can't confirm an outcome or resolve its services. It
  logs the failure, waits `FailureDelay` and goes on, so alert on its log entries
  ([what each means](../src/Gloaming.Messaging/Gloaming.Messaging.Hosting/README.md#a-failed-attempt-doesnt-stop-the-host)).
  When a hosted service of your own stops the host, .NET 11 throws its fault from `RunAsync`.
- **`OutgoingMessage.FromPayload` takes the trace context of the current activity** unless you pass one.
  For a message without trace context, use the constructor. Malformed trace context is dropped without
  an exception.
- **A stored row that can't be read is dead-lettered** with the code `materialization-failed`, without
  asking your failure policy. Include that code in your monitoring.
- **The accounting exceptions are no `AggregateException` any more.** Read `InnerException` and
  `AccountingFailure`.
- **Text is bounded.** Message names, tenant keys and correlation and causation IDs have at most 256
  UTF-16 code units, route, producer, subscription and scope keys also no trailing space. Others throw
  `ArgumentException` ([key rule](../src/Gloaming.Messaging/Gloaming.Messaging/README.md#shared-storage-rules)).
- **A key holds no character below U+0020,** such as a tab or a line break. A route, producer, subscription
  or scope key, a contributor ID, a workflow type or a workflow's tenant key that has one throws
  `ArgumentException`. Finish the work stored under it on 0.3.0, then rename it: the new key doesn't find the
  old rows, so a message received again under a new producer or subscription key is processed again.
- **A failure code** still has at most 128 units, and now no trailing space or NUL either. When your
  policy returns another one, the call throws the accounting exception, a dispatch inside
  `OutboxOutcomeNotConfirmedException`
  ([failure codes](../src/Gloaming.Messaging/Gloaming.Messaging/README.md#failure-codes)).
- **Commit after a redrive and after a retention batch.** 0.3.0 committed them itself.
- **A backlog read sees the writes of its own transaction.**
- **A retention cutoff in the future is no longer refused** and deletes all completed work of the
  route, or of the subscription's producer, so check the one that you compute.

**Telemetry** has other names. Update dashboards, alerts and samplers
([observability](../src/Gloaming.Messaging/docs/observability.md)):

| 0.3.0 | 0.4.0 |
| --- | --- |
| Span `gloaming.outbox.dispatch` | `gloaming.messaging.outbox.dispatch` |
| Span `gloaming.inbox.process` | `gloaming.messaging.inbox.process` |
| Span attribute `gloaming.messaging.correlation_id` | `messaging.message.conversation_id` |
| Metric tag `operation` | `messaging.operation.name` |
| Metric tag `result` | `gloaming.messaging.result` |

Log categories follow the new namespaces: `Gloaming.Messaging.EntityFrameworkCore.Hosting.…` is
`Gloaming.Messaging.Hosting.…`, and `Gloaming.Messaging.EntityFrameworkCore.Postgres.…` is
`Gloaming.Messaging.Postgres.…`. Update log filters and alerts that name one.

### Messaging: due intents, contribution sets and recurrence

The contracts are in `Gloaming.Messaging`, the stores in `Gloaming.Messaging.Postgres`. Every operation
takes the transaction first and writes at once, as for the [outbox](#messaging-outbox-and-inbox).

| 0.3.0 | 0.4.0 |
| --- | --- |
| `new PostgresDueIntents<TContext>(db)`, `AddPostgresDueIntents<TContext>()` | `new PostgresDueIntents<TContext>(dueIntents, outbox)`, `AddPostgresDueIntents<TContext>(dueIntents, outbox)`. Release writes to the outbox table directly |
| `intents.Stage(key, dueAt, message)` | `await intents.StageAsync(transaction, key, dueAt, message, token)` |
| `ReleaseAsync(scope, cutoff, maximum: …)` | `ReleaseAsync(transaction, scope, cutoff, maxCount: …)` |
| `SuppressAsync(…)`, and `AddAsync(…)`, `TimeoutAsync(…)` of the contribution sets | The same methods with the transaction first |
| `DueIntentState.Cancelled`, `DueIntentSuppression.AlreadyCancelled` | `DueIntentState.Suppressed`, `DueIntentSuppression.AlreadySuppressed`. The stored number is the same |
| `DueIntentState`, `ContributionSetState`, `RecurringIntentState` | The namespace `Gloaming.Messaging.StorageAuthoring`. No operation takes or returns them; they name the stored numbers of the state columns |
| `new PostgresContributionSets<TContext>(db)` | `new PostgresContributionSets<TContext>(sets, contributions, outboxStore, dueIntentStore)` |
| `AddPostgresContributions<TContext>()` | `AddPostgresContributionSets<TContext>(sets, contributions)` |
| `sets.Register(key, definition)` | `await sets.RegisterAsync(transaction, key, definition, token)` |
| `ContributionSetDefinition.Expected` is a `ReadOnlyCollection<string>` | It is an `IReadOnlyList<string>` |
| `new PostgresRecurringIntents<TContext>(db)` | `new PostgresRecurringIntents<TContext>(recurring, dueIntentStore)` |
| `AddPostgresRecurrence<TContext>()`, resolved as `PostgresRecurringIntents<TContext>` | `AddPostgresRecurringIntents<TContext>(recurring)`, resolved as `IRecurringIntents<TContext>` |
| `RecurrenceDefinition.Every(version, anchor, interval, missed)` | `new IntervalRecurrenceCalendar(version, anchor, interval)`, and `missed` as an argument of its own |
| `RecurrenceDefinition.Cron(version, …, rulesVersion, missed)` | `new CronRecurrenceCalendar(version, …, rulesVersion)` in `Gloaming.Messaging.Cronos`, and `missed` as an argument of its own |
| `recurring.Register(key, definition)` | `await recurring.RegisterAsync(transaction, key, calendar, missed, token)` |
| `recurring.PlanAsync(key, definition, observedAt, maximumExamined: …, envelope)` | `recurring.PlanAsync(transaction, key, calendar, missed, observedAt, maxExamined: …, envelopeFactory)`. Make the `envelope` function the `Create` of a class that implements `IRecurrenceEnvelopeFactory` |
| `StopAsync(key, maximum: …)`, `CatchUp(maximum: …)` | `StopAsync(transaction, key, maxCount: …)`, `CatchUp(maxCount: …)` |
| `new ContributionConflictException()` | It takes the key and the contributor ID, and has both as properties |
| `DueIntentRecord`, `ContributionSetRecord`, `ContributionRecord`, `RecurringIntentRecord` | Removed. Read the tables with SQL |

- **The registrations no longer bring each other.** Contribution sets need the outbox and due intents
  registered, recurrence needs due intents.
- **`ReleaseAsync` copies an unreadable or oversized occurrence** instead of skipping or refusing it. The
  dispatcher dead-letters an unreadable one.
- **A `ContributionValue` name** has at most 256 UTF-16 code units, without NUL or an unpaired
  surrogate; its constructor throws `ArgumentException` for others.
- **`PlanAsync` with an earlier `observedAt` than the last one no longer throws.** It plans at the last
  one.

### Messaging: workflows

The types are in the namespace `Gloaming.Messaging`, and the store writes on your transaction. Finish or
abandon every running workflow on 0.3.0 first.

| 0.3.0 | 0.4.0 |
| --- | --- |
| `using Gloaming.Messaging.Workflows` and `….EntityFrameworkCore` | `using Gloaming.Messaging` and `Gloaming.Messaging.Postgres` |
| `AddWorkflow<TContext, TStart, TState>(provider => definition)` | `AddPostgresWorkflow<TContext, TStart, TState>(table, definition)`, with the definition built once. It also needs `AddPostgresOutbox<TContext>(outbox)` |
| `new EfWorkflow<TContext, TStart, TState>(…)` | `new PostgresWorkflow<TContext, TStart, TState>(table, outboxStore, definition)` |
| `StartAsync(key, …)`, `HandleReplyAsync(key, …)`, `SignalAsync(key, …)`, `ReadAsync(key, …)` | The same methods with the transaction first |
| `StartWith(Start)`, `OnReply<TReply>(…, Reserved)`, `OnSignal<TSignal>(…, Retry)` with your methods | The same calls with `new Start()`, `new Reserved()`, `new Retry()`. Make each method the `Handle` of a class that implements `IWorkflowStartHandler<TStart, TState>`, `IWorkflowReplyHandler<TState, TReply>` or `IWorkflowSignalHandler<TState, TSignal>` ([the handlers](../src/Gloaming.Messaging/docs/workflows.md#write-the-handlers)) |
| `WorkflowTurn<TState>.Request(…)`, `.WaitForInput(…)`, `.Complete(…)` | `WorkflowTurn.Request(…)`, `.WaitForInput(…)`, `.Complete(…)`. The state's type is inferred, so write `new OrderState(…)` where you wrote `new(…)` |
| `ConfigureWorkflows(schema, table, jsonType)` | [The mapping or the DDL](#messaging-tables) |
| `key with { … }`, or a deconstructed `WorkflowKey` | `new WorkflowKey(id, tenantKey)` and its properties. The constructor refuses an empty ID or an invalid tenant key |
| `WorkflowInstanceRecord` | Removed. Read the table with SQL |

- **A turn writes at once and needs no `SaveChanges`.** Roll back after one that threw.
- **The definition's handlers run concurrently,** one instance of each, so they hold no scoped service.
- **Competing operations on one workflow wait for each other.** 0.3.0 let the later one fail at its
  save, a start with `DbUpdateException`, a reply or signal with `DbUpdateConcurrencyException`. A retry
  on these no longer runs: the later one now answers as if you had called it after the other. An equal
  start or reply returns the stored workflow, and a signal that the workflow no longer waits for throws.
  A reply that arrives while the start is uncommitted waits too, and is refused when the start rolls back.
- **A turn throws in a transaction that isn't `ReadCommitted`;** `ReadAsync` takes any.
- **A failure of the database is the driver's exception,** not `DbUpdateException`.
- **A handler that returns null throws `InvalidOperationException`.** An inbox failure policy that
  classifies by exception type sees this one and those of the [exception table](#exception-types).

**Database.** The table has other column names ([both ways to change it](#messaging-tables)). On
PostgreSQL a role that starts workflows needs `UPDATE` beside `SELECT` and `INSERT`. The `operations`
column holds an object, `{"Protocol":1,"Operations":[…]}`, where 0.3.0 stored the array alone, and the
property names are in PascalCase, such as `RequestName` for `requestName`: update raw SQL that reads it.

### Messaging: tables

All six kinds of table have other columns, keys, checks or indexes than in 0.3.0. Choose one of two ways
for each context:

**Keep them in the EF model,** with the mapping package `Gloaming.Messaging.EntityFrameworkCore.Postgres`.
Replace each call, with the schema and table name that the old one used or defaulted to, and add a
migration.

| 0.3.0 | 0.4.0, each table as a `StorageTable` |
| --- | --- |
| `ConfigurePostgresOutbox` | `ConfigurePostgresOutboxTable` |
| `ConfigurePostgresInbox` | `ConfigurePostgresInboxTable` |
| `ConfigurePostgresDueIntents` | `ConfigurePostgresDueIntentTable` |
| `ConfigurePostgresContributions` | `ConfigurePostgresContributionTables` |
| `ConfigurePostgresRecurrence` | `ConfigurePostgresRecurringIntentTable` |
| `ConfigureWorkflows` | `ConfigurePostgresWorkflowTable` |

**Or take them out of the model.** Remove the calls, and `ConfigureOutbox` and `ConfigureInbox`. EF then
scaffolds a `DropTable` for each. Put the text of `PostgresMessagingSchema.Create…TableSql` after it.

- **A table that is dropped and created has no grants, policies or row security.** Run yours again;
  nothing reports that they are missing.
- **With the mapping, the migration renames columns:** `owner_key` to `tenant_key` in the outbox,
  `destination` to `route_key` in the outbox and the due intents, `quarantined_at` to `dead_lettered_at`
  in the inbox, and every workflow column to `snake_case`. Update raw SQL, grants and policies that name
  one.
- **It also changes the type** of `route_key` in the outbox and the due intents, and of
  `subscription_key` and `producer_key` in the inbox, from `text` to
  `character varying(256) COLLATE "C"`. That fails while a row holds a route, subscription or producer
  key of more than 256 characters. It also fails while a policy or a view names one of these columns: drop
  that first, and create it again after the migration.
- **The recurrence table has a new check, `ck_recurrence_json`,** that its definition and progress are
  JSON. It needs PostgreSQL 16 or later, so upgrade an older server first. The mapping's migration adds
  it, and the DDL text has it. If you keep the table in another way, add the check from that text:
  verification fails without it.
- **Three tables gain a nullable time column.** Apply the migration scaffolded from the new mappings
  before running the stores. If you maintain these tables with SQL, use `ALTER TABLE` with
  `ADD COLUMN completed_at timestamp with time zone` for workflows,
  `ADD COLUMN closed_at timestamp with time zone` for contribution sets and
  `ADD COLUMN stopped_at timestamp with time zone` for recurring generations. The definitions are in
  `PostgresMessagingSchema.CreateWorkflowTableSql`, `CreateContributionTablesSql` and
  `CreateRecurringIntentTableSql`. Adding the columns leaves them null on existing rows. Dropping and
  recreating the tables loses those rows.
- **Tenant ownership or a query filter on these tables has no effect** on Gloaming's SQL. Use
  [row security](#tenant-ownership-and-row-security).
- **An inbox intake login with column grants needs more columns.** Without `SELECT` on `failure_count`,
  `failures_since_redrive`, `trace_parent` and `trace_state`, the first repeated delivery fails with
  42501 ([all grants](../src/Gloaming.Messaging/docs/inbox-recovery.md#schema-and-grants)).
- **A login that runs outbox or inbox retention needs `UPDATE` on one column** of that table, such as
  `last_redriven_at`, and under row security also a policy for `UPDATE` that admits the completed rows. Without
  the grant every call fails with 42501. Without the policy it deletes nothing and returns zero (all grants:
  [outbox](../src/Gloaming.Messaging/Gloaming.Messaging.Postgres/README.md#outbox-retention),
  [inbox](../src/Gloaming.Messaging/Gloaming.Messaging.Postgres/README.md#inbox-retention)).
- A table name longer than 63 UTF-8 bytes throws `ArgumentException`.

### Messaging: RabbitMQ

| 0.3.0 | 0.4.0 |
| --- | --- |
| `RabbitMqSession.OpenAsync(factory => …, new RabbitMqSessionOptions(protocolTimeout, closeTimeout), token)` | `RabbitMqSession.OpenAsync(connectionFactory, closeTimeout, logger, token)`, with a `ConnectionFactory` of your own. Set its `ContinuationTimeout` to the protocol timeout |
| `session.ObserveTerminalShutdown(stop, onLost)` | `session.WaitForTerminalShutdownAsync(stop)`, awaited beside the running host and not before `RunAsync`. It returns when the session is lost: do then what `onLost` did. Cancelling `stop` or disposing the session ends it with `OperationCanceledException`, which is no loss ([example](../src/Gloaming.Messaging/Gloaming.Messaging.RabbitMQ/README.md#example)) |

`WaitForTerminalShutdownAsync` throws `InvalidOperationException` on a session with automatic recovery,
which is the client's default. Set `AutomaticRecoveryEnabled = false` on the factory to be told of a
loss.

Catch `OperationCanceledException`, not `TaskCanceledException`, for an `OpenAsync` or
`CreateChannelAsync` that you cancel. When the client reports your cancellation with a token of its
own, its exception is now the inner one, and the exception you catch has your token. 0.3.0 threw the
client's. Keep your `catch` of `BrokerUnreachableException`: an ordinary broker error keeps its
type.

### Storage verification

`VerifyGloamingStorageAsync` of `Gloaming.StorageVerification` is new. It compares every table that you
registered with the live database, and nothing calls it for you.

- **The container must support keyed services,** also when you never make the call. The registrations of
  Messaging, command receipts and row security record their tables as keyed services.
- **The call needs rights** on the database, on PostgreSQL `TEMPORARY`, which every role has unless you
  revoked it ([what it needs](../src/Gloaming.StorageVerification/README.md#what-it-needs)).

### Modular monolith patterns

The npm package and its installer are gone. Delete the `modular-monolith-patterns` folder from your
agent's skills folder, with its `.gloaming-skill.json`, and
[copy the folder](../modular-monolith-patterns/README.md) from the tag `gloaming-v0.4.0`. Its documents
are in `references/` now, so update links into them.
