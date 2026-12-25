# Gloaming.Persistence.EntityFrameworkCore.Postgres

Optional PostgreSQL row-level security (RLS) for tenant-owned tables. It reads the already
established Gloaming Tenancy scope and sets it in PostgreSQL: transaction-local by default, with
opt-in connection scope for commands outside a transaction. Core Tenancy and ownership remain
independent of this package, PostgreSQL and consumer Access/FGA policy.

[ADR 0041](../../../docs/adr/0041-postgres-tenant-row-security-scope.md) records the decisions
and rejected alternatives behind this contract.

## Options

| Feature | API | When to use | Cost or obligation |
| --- | --- | --- | --- |
| [Tenant-owned tables](#setup-once) | `HasRlsSetting`, `HasTenantOwnership(...).WithRls()`, `AddPostgresTenantRowSecurity` | A table with EF tenant ownership: `string` on `text`/`varchar` or `Guid` on `uuid` | Protects nothing in the database until its policies are deployed |
| [Policy-only tables](#policy-only-tables) | `WithRlsPolicy(propertyName)` | Tables another Gloaming package configures: audit, agent and conversation history | No EF filter or save validation; NULL rows are hidden; text columns must hold the exact tenant text |
| [Transaction-local context](#existing-operation-owner-begins-the-transaction) | Default: `RlsScope.Transaction` | The operation owner begins a transaction around the work | Every command on a selected context, reads included, needs that transaction |
| [Connection scope](#opt-in-connection-scope) | `AddPostgresTenantRowSecurity<TContext>(RlsScope.TransactionOrConnection)` | Reads outside a transaction | One extra round trip per EF-opened connection; reset-enabled Npgsql; no external transaction or statement poolers |
| [Same-tenant adoption](#same-tenant-adoption) | `UseRls` on the adopting context's options, then `Database.UseTransaction` | One atomic write across two selected contexts on one connection | Only the owner ends the transaction |
| [Policy deployment](#deploy-policies-apply-then-verify) | `TenantRowSecurityInventory.ApplyAsync`, or `GenerateApplyScript` for your own tooling | After every migration, as the migration authority | `dotnet ef` doesn't put policies in migration scripts; a migration that retypes or drops a policy column drops its policy first |
| [Deployment verifier](#verify-the-deployment) | `TenantRowSecurityInventory.VerifyAsync` | After `ApplyAsync`, at deployment or startup, with the runtime login | Writable endpoint; `TEMPORARY` for the runtime login |
| [The one storage verification](#in-the-one-storage-verification) | `VerifyGloamingStorageAsync`, from [StorageVerification](../../Gloaming.StorageVerification/README.md#verify-everything-that-is-registered) | To verify the policies together with the module's other Gloaming storage | A connection of the runtime login; a registered context that can be created without a tenant |
| [Tenantless lanes](#tenantless-lanes) | `exemptRoles`, `TenantRowSecurityInventory.VerifyLaneAsync` | Deliberate cross-tenant work | Its own context type, login and exempt role; lane code sets ownership and refuses tenant operations itself |

Every option shares the [limits and consumer obligations](#limits-and-consumer-obligations).
[Consumer and proofs](#consumer-and-proofs) links the executable usage and PostgreSQL tests.

## Setup once

Keep ordinary ownership filtering/validation, declare the context's tenant setting once and
select the protected tables:

```csharp
modelBuilder.HasRlsSetting("consumer.partition_key");
notes.HasTenantOwnership(
        row => row.Partition,
        () => RequiredPartition,
        "PartitionScope")
    .WithRls();
```

`RequiredPartition` reads the same operation's
`ITenantContextAccessor.Current.RequireTenant().Value`. `HasRlsSetting` declares the context's
one qualified lowercase setting name, which every selected table uses; a later call replaces it,
and a model that selects a table without it fails at its first save, transaction, command or,
in connection scope, EF open, before any SQL runs. Supported mappings are ordinary unshared
single tables with unconverted, non-nullable `string` ownership on PostgreSQL `text` or
`character varying` (`varchar`), or unconverted, non-nullable `Guid` ownership on `uuid`.
Blank-padded `character` remains unsupported; exact trailing spaces distinguish keys. Named EF
filters, ownership concurrency and tracked-write validation stay in place. Static model
validation is cached per completed model; tenant values and services are resolved from the
runtime scope.

For `Guid` ownership, parse the operation tenant in the key expression:

```csharp
internal Guid RequiredTenant => Guid.Parse(tenancy.Current.RequireTenant().Value);

modelBuilder.HasRlsSetting("consumer.tenant_id");
ledger.HasTenantOwnership(row => row.TenantId, () => RequiredTenant, "TenantScope")
    .WithRls();
```

An ordinary selected entity may contain native EF scalar/nested/optional complex values in
ordinary columns alongside JSON complex values/collections on its own table. Complex-only
changes use the existing save validator, ownership concurrency predicate and database policy.
Shared/inherited/split entity mappings and owned entities remain rejected. The
[base relational contract](../Gloaming.Persistence.EntityFrameworkCore/README.md#native-relational-complex-value-setup)
and [JSON contract](../Gloaming.Persistence.EntityFrameworkCore/README.md#native-json-value-setup-and-compatibility)
describe verified shapes and consumer migration obligations. The adapter shares the base
package's table/graph classifier and checks selected completed models even when only a
dependent entry changes. An owned dependent's separate table is not protected by declaring a
policy only on its owner's table; such graphs remain rejected. Ordinary independently mapped
relationship rows remain consumer-owned and need their own ownership declarations,
tenant-bearing relationships and policy deployment where selected.

Register the capability, which also installs its native interceptor:

```csharp
services.AddDbContext<NotesContext>(options => options.UseNpgsql(runtimeConnection));
services.AddTenantOwnershipValidation<NotesContext>();
services.AddPostgresTenantRowSecurity<NotesContext>();
```

The registration installs one scoped interceptor implementing EF's transaction, connection and
command interfaces on the options the container builds for the context, and the [save
coordinator](../../Gloaming.EntityFrameworkCore/README.md#execution-and-extension), which then
requires a registration for every capability the context's model declares. Options you build by
hand, as for [same-tenant adoption](#same-tenant-adoption), need `UseRls<NotesContext>(provider)`,
which installs both. Installation is idempotent; a second registration for one context type throws
`InvalidOperationException`. The registration's optional `scope` defaults to
`RlsScope.Transaction`; see [connection scope](#opt-in-connection-scope) for
`RlsScope.TransactionOrConnection`. It applies to every context of that type. Runtime state is per
operation scope: connection-scope sessions, the open transactions selected contexts began, adopter
bindings and the last connection string that passed the pool-mode check. None is process-wide.

Registration protects nothing in the database by itself: deploy the selected tables' policies
with [apply, then verify](#deploy-policies-apply-then-verify).

## Policy-only tables

Some tables in a selected context are scoped only by their deployed policy, without EF tenant
ownership: Gloaming audit history, agent history and checkpoints, and conversation entries.
Those packages configure the entity and don't depend on this package; the consumer selects the
policy column on the builder they return:

```csharp
modelBuilder.ConfigureAudit("workspace", "history")
    .WithRlsPolicy(nameof(AuditRecord.TenantKey));
modelBuilder.ConfigureAgentHistory("workspace")
    .WithRlsPolicy(nameof(AgentHistorySnapshot.PartitionKey));
```

`WithRlsPolicy(propertyName)` works on any `EntityTypeBuilder`. The property is an
unconverted `string` on `text` or `character varying`, or a `Guid` on `uuid`, and may be
nullable. The entity must be an ordinary, unshared single-table mapping, the shape the public
`SupportsTenantOwnership()` accepts for ownership. It adds no EF filter or save validation. The
table uses the context's one setting and, like `WithRls`, selects the context for runtime
setup, so a context whose only selected tables are policy-only also fails closed on reads
without a transaction unless it opts in to [connection scope](#opt-in-connection-scope).
`ApplyAsync` [deploys its policy](#deploy-policies-apply-then-verify) for the column type the
property maps to.

Under the policy, rows whose column is NULL are invisible, and inserting NULL is rejected:
existing audit rows with a NULL `tenant_key` disappear when the policy is deployed. Backfill or
remove those rows before the policy is applied; afterwards the runtime login reaches them
only through a [tenantless lane](#tenantless-lanes). Gloaming treats agent and conversation
`PartitionKey` as opaque and can't check it, so the consumer must write exactly the string the
setting carries, the current `TenantId.Value`, in every context that uses the setting, for
example `tenantGuid.ToString("D")` when the host creates tenant IDs from that text. Rows
under any other value are hidden.

## Existing operation owner begins the transaction

```csharp
await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
// Tenant context is already established in PostgreSQL when BeginTransactionAsync returns.
var notes = await database.Notes.ToArrayAsync(cancellationToken);
await database.SaveChangesAsync(cancellationToken);
await transaction.CommitAsync(cancellationToken);
```

No explicit tenant-context call, additional DI scope or RLS-specific
scope is needed per query/transaction. Existing HTTP middleware admits and initializes tenancy
once per request; worker hosts do so once per operation. The existing request/operation owner
still begins and ends the native transaction. This package adds no request transaction owner.

The interceptor's `TransactionStarted`/async callback receives the native transaction before EF
publishes `CurrentTransaction`. It executes a separate parameterized
`pg_catalog.set_config(setting, tenant, true)` using that exact native transaction. The setup
refuses a nonempty authorizing baseline and verifies the returned tenant. If setup
fails/cancels, it disposes the unpublished native transaction, rolling it back before the
failed attempt returns.
Transaction setup, connection-scope setup and the [adoption check](#same-tenant-adoption) call
`pg_catalog.current_setting` and `pg_catalog.set_config` by schema-qualified name, compare with
`OPERATOR(pg_catalog.=)`, and the adoption check compares under `pg_catalog."C"`, so a function,
operator or collation of the same name earlier on the search path can't take their place.
The command guard checks transaction presence and exact connection/transaction identity; it
performs no setup and rewrites no SQL/results. The existing save capability rejects saves
without a caller transaction before EF can choose an implicit save-only transaction.

**By default, all EF commands on a selected context require a transaction**, including reads,
bulk/raw SQL and queries of its global tables. Reads without a transaction fail instead of
silently returning no rows. Unselected models require neither tenancy nor a transaction. If a
protected request currently has no transaction, its existing operation owner must begin one
once around the work, or the context opts in to connection scope.

Commit/full rollback ends local context immediately, even on an open connection; in connection
scope, the session value set at open remains. Each new
transaction establishes it again. Ordinary savepoints are created after setup, so rolling back
to them retains the tenant. Retry the whole failed attempt from fresh database state; do not
change tenancy or the setting behind EF. Apart from connection scope's per-open-connection
record, there is no in-memory readiness flag or tenant rebinding; the remembered pool-mode
verdict covers only the connection string, not the session.

Gloaming ships no manual setup call. A consumer that sets the tenant itself runs one
parameterized `pg_catalog.set_config(setting, tenant, true)` on its own transaction, without
this interceptor's baseline refusal, pool-mode checks or command guard.

In transaction scope a connection string with `No Reset On Close=true` works. The tenant value
ends with its transaction, and Npgsql rolls back a transaction that is still open when the
connection closes, with or without the reset. What the reset would also clear is what your own
SQL leaves on the session, such as a role, a search path or a temporary table: the next lease of
that connection, for any tenant, then finds it. If your SQL left a value in the tenant setting
itself, the next selected context fails its setup, but an unselected context or a direct ADO.NET
command would run under that value.

## Opt-in connection scope

A context type whose reads run outside a transaction can opt in at registration:

```csharp
services.AddDbContext<NotesContext>(options => options.UseNpgsql(runtimeConnection));
services.AddPostgresTenantRowSecurity<NotesContext>(RlsScope.TransactionOrConnection);

// No transaction: EF opens the connection, the tenant is set for that open lifetime.
var notes = await database.Notes.ToArrayAsync(cancellationToken);
```

When EF opens the context's connection itself (`ConnectionOpened`/async), the interceptor runs
a separate parameterized `pg_catalog.set_config(setting, tenant, false)`. As in transaction
setup, it refuses a nonempty baseline and verifies the returned tenant. Only then does it record
that this open connection belongs to the operation tenant. The record ends when the connection
leaves the Open state, including a close outside EF; a reopen outside EF is not initialized. If
setup fails or is cancelled, the interceptor closes the connection before the failed open
returns, so the context cannot use an unverified session.

The command guard then accepts reads, bulk statements and raw SQL on that connection without
a transaction. Policies apply to them exactly as in a transaction. Saves still require the
caller's transaction. A transaction begun on an initialized connection sets and verifies the
transaction-local value as usual; it accepts the session value as baseline only when this
interceptor set it for the same tenant, and refuses any other. Committing or rolling back ends
only the local value, so the session keeps the same tenant until the connection closes.

**Cost and boundaries:**

- One extra round trip per EF-opened connection. In autocommit, EF opens a connection for each
  query, so that is one extra round trip per query. A context opened once with
  `OpenConnection` pays it once.
- Only connections EF opens qualify. A connection supplied with `UseNpgsql(connection)`
  already open produces no open callback, so it stays transaction-only, and commands on it
  without the context's own transaction are rejected. The record belongs to the scoped
  interceptor, so the one exception is a connection that a context of the same type in the same
  operation scope opened and initialized for the same tenant. A supplied connection that is
  still closed is opened by EF and qualifies.
- Every EF open on a selected context requires the operation tenant. A tenantless or
  uninitialized tenancy context fails at the open instead of the first command.
- `No Reset On Close` is refused when EF opens the connection. A transaction on a connection the
  caller opened sets only a transaction-local value and accepts it.
- Ambient transactions stay rejected; one that is current when EF opens the connection fails the
  open. A System.Transactions transaction enlisted with
  `Database.EnlistTransaction` counts as ambient: once it is enlisted, commands on the
  initialized connection are rejected. Adopted transactions follow
  [same-tenant adoption](#same-tenant-adoption).

Pool isolation relies on Npgsql's reset-on-close. When a pooled connection closes, Npgsql queues
`DISCARD ALL`, or its prepared-statement-preserving reset when automatic preparation is on, and
sends it before the next lease's first statement. Together with the empty-baseline refusal, a
reused physical connection either starts clean or fails setup; it never inherits another
tenant. The session value does remain on the idle backend until the next lease. The interceptor
sends no `RESET` on close, and Gloaming makes no promise to discard a physical connection whose
reset fails.

## Same-tenant adoption

Two selected contexts that share one setting and one connection can write atomically. The
owning context begins the transaction as usual; the adopting context joins that open
transaction with EF's `UseTransaction`. Adoption is bound to the owner's transaction
lifetime, which Gloaming observes from begin to commit, rollback or dispose.

A typical case is a module with a second context of its own, such as a journal beside its notes,
whose rows must commit together with the rows of the first. The module begins the transaction on
one context, builds the other on that connection and adopts the transaction.

Contexts of two modules pass the same checks, but one transaction then couples the modules, and
Gloaming doesn't recommend that for most cases
([data ownership](../../../modular-monolith-patterns/references/data-ownership.md#no-transaction-across-modules)).
When two modules must change together, let each commit its own change and connect them durably,
with [messages](../../Gloaming.Messaging/README.md) or a
[workflow](../../Gloaming.Messaging/docs/workflows.md).

Register the adopting type at startup, along with the owning type's usual registration:

```csharp
services.AddPostgresTenantRowSecurity<JournalContext>();
services.AddTenantOwnershipValidation<JournalContext>();
```

In the established tenant operation, with `provider` the operation's scoped service provider:

```csharp
await using var transaction = await notes.Database.BeginTransactionAsync(cancellationToken);
notes.Notes.Add(decision);
await notes.SaveChangesAsync(cancellationToken);

// Adopting-context recipe: native options on the owner's connection, then UseRls with the
// same operation's scoped provider.
var options = new DbContextOptionsBuilder<JournalContext>()
    .UseNpgsql(notes.Database.GetDbConnection());
options.UseRls<JournalContext>(provider);
await using var journal = new JournalContext(options.Options, tenancy);
await journal.Database.UseTransactionAsync(transaction.GetDbTransaction(), cancellationToken);

journal.Entries.Add(entry);
await journal.SaveChangesAsync(cancellationToken);
await transaction.CommitAsync(cancellationToken); // Both writes commit or roll back together.
```

Build the adopting context's options with `UseRls` and the owner's operation provider. Options built
with `UseNpgsql(connection)` alone skip the interceptor, so they have neither the adoption check nor
the command guard; that setup is unsupported. There is no opt-in: the checks below decide every
`UseTransaction` on a selected context.

Each transaction a selected context begins and initializes is recorded in the operation scope
as one owner lifetime. `TransactionUsed`/async accepts a transaction only when it is such a
lifetime, still open, for the adopting context's setting name and the operation tenant. It then
runs one parameterized read, `pg_catalog.current_setting(setting, true)`, on the transaction and
requires the value to still equal the tenant exactly, compared under `COLLATE pg_catalog."C"`.
Rejected, with the transaction left untouched:

- an empty or cleared setting, or one set to another tenant;
- another setting name;
- a transaction that an unselected context or the caller began, or that an owner began in
  another operation scope;
- a transaction begun outside a selected owner on a connection that connection scope
  initialized for the same tenant: it carries the tenant, but Gloaming didn't see it begin;
- an owner transaction that was committed, rolled back or disposed, or whose commit or rollback
  failed;
- ambient transactions.

The adopting context stays bound to the one lifetime it joined, and only the owner ends it: the
adopting context's commit and rollback are always rejected, before any SQL and without ending
the lifetime, also when it passed `UseTransaction` the owner's transaction id. The owner is
matched by its EF connection, not by transaction id alone, which `UseTransaction` lets a caller
choose.
Disposing an adopted EF transaction never ends the native transaction, because EF doesn't own
it. The adopting context's commands, saves and savepoints are accepted only while that lifetime
is open on the same native object. Npgsql reuses the native transaction object for the next
transaction on the same physical connection; once the owner's transaction ends, an adopting
context that still holds the object is rejected before any SQL, even when the object carries a
newer transaction. Savepoints the adopting context creates come after the setting, so rolling
back to them keeps the tenant. A rejected, failed or cancelled adoption check records nothing
and never ends or disposes the transaction; its owner rolls it back as usual. Cancelling during
the check cancels that statement on the server, which aborts the transaction like any other
cancelled statement, so the owner can only roll it back.

Limits:

- Commit, roll back and dispose the transaction only through the owner, never directly on the
  native transaction, with transaction-control SQL, through a context built without `UseRls`
  or through a context without a selected entity. Gloaming observes the lifetime through EF
  and refuses only the bound adopting context's commit and rollback; it doesn't reject those
  other routes, and ending the transaction through them is unsupported. A selected context
  built with another operation scope's provider can't adopt the transaction at all.
- A context without a selected entity has no adoption check, command or savepoint guard. Once
  it adopts an owner's transaction, its SQL, savepoints, commit and rollback run in the owner's
  transaction unchecked.
- The owner and the adopting contexts share one operation scope and its tenant. This is the
  owner's lifetime only; there is no join count or coordinated commit across participants.
- The adopting context receives the connection already open, so connection scope doesn't
  initialize that open lifetime for it. If EF later reopens the connection for the adopting
  context after the owner closed it, that is an ordinary EF open, and EF drops the adopted
  transaction.
- Adoption across databases or connections is unsupported.

## Deploy policies: apply, then verify

Policies are deployed from the model, not written into migrations. Deployment is one step of
two calls, after the migrations are applied: `ApplyAsync` on a context connected as the migration
authority, then the [verifier](#verify-the-deployment) with the restricted runtime login.

Build the migration context's options by hand, without `UseRls`. A context from the container has
the tenant interceptor that `AddPostgresTenantRowSecurity` installs, and deployment has no operation
tenant, so `MigrateAsync`, `EnsureCreatedAsync` and `ApplyAsync` fail on it with `Tenant context has
not been initialized.` Initializing a tenant is no remedy: in the default scope `MigrateAsync` then
fails because it has no owning transaction.

```csharp
// The same context type, so the same selected model, on the migration connection.
var ownerOptions = new DbContextOptionsBuilder<NotesContext>()
    .UseNpgsql(migrationConnection)
    .Options;
using var tenancy = new TenantContextAccessor();
await using var migrations = new NotesContext(ownerOptions, tenancy);
await migrations.Database.MigrateAsync(cancellationToken);
await TenantRowSecurityInventory.ApplyAsync(migrations, cancellationToken);
await TenantRowSecurityInventory.VerifyAsync(migrations, runtimeConnection, cancellationToken);
```

Run both together. The tenant interceptor reads no policy catalog: a selected context sets its
tenant whether or not the policies exist, so a database that was migrated but never applied runs
with only the EF filters, and policy-only tables with no protection, while every runtime check
passes. The verifier is the check that the policies are deployed. A host can also run it at
startup, to refuse a database whose policies changed since.

For each table selected with `WithRls` or `WithRlsPolicy`, `ApplyAsync` drops the reserved
`gloaming_tenant` and `gloaming_tenant_exempt` policies if they exist, enables and forces RLS, and
creates the policies again from the model's policy column, setting, column type and
[exempt roles](#tenantless-lanes). It quotes identifiers and creates one `FOR ALL TO PUBLIC`
policy with both clauses. `ApplyAsync`, `GenerateApplyScript` and `VerifyAsync` refuse a selected
table's schema, name or policy column of more than 63 UTF-8 bytes, whatever the database's
encoding, with an `ArgumentException` that names it, before they send any SQL. A UTF-8 database
would truncate such a name silently. For a `text` or `character varying` column:

```sql
USING ("partition" COLLATE "C" = NULLIF(current_setting('consumer.partition_key', true), ''))
WITH CHECK ("partition" COLLATE "C" = NULLIF(current_setting('consumer.partition_key', true), ''))
```

USING restricts eligible stored rows for reads/updates/deletes; WITH CHECK rejects foreign
inserts and ownership changes. Exact `C` comparison preserves opaque tenant distinctions even
on case-insensitive columns. These policies apply to bulk/raw SQL and native commands using
the same transaction, including when EF filters are disabled. Ownership stays consumer-populated.

For a column the model maps to `uuid`, both clauses cast the setting, not the column, so the
column's index stays usable, and omit `COLLATE`, which PostgreSQL rejects on `uuid`:

```sql
USING ("tenant_id" = NULLIF(current_setting('consumer.tenant_id', true), '')::uuid)
```

For a `text` or `character varying` column, PostgreSQL can use an index for the policy only when
that index has the `C` collation. An index with any other collation, the database default
included, serves the ownership filter's comparison but not the policy's. Queries without that
filter (policy-only tables, raw SQL, `IgnoreQueryFilters`) then read every tenant's rows to find
their own, unless another condition narrows them. Give the collation to the column, for every
index and key on it, or to one index:

```csharp
notes.Property(row => row.Partition).UseCollation("C");
history.HasIndex(row => row.TenantKey).UseCollation("C");
```

Changing the collation of a deployed policy column is a retype, which
[drops the policy first](#deploy-policies-apply-then-verify).

A missing or empty setting denies every row and rejects writes. A tenant that is not a `Guid`
fails the cast on the first protected statement, which aborts the transaction.

One setting may protect both `uuid`-owned tables and `text`-policy tables, such as an audit
`tenant_key`. The `uuid` policy matches any spelling of the same `Guid`; the `text` policy
matches only the exact string, so rows under another spelling are hidden, not leaked. Admit one
spelling per tenant, for example `Guid.ToString("D")`, and write exactly that value to
text-policy columns. Text-policy tables declared with `WithRlsPolicy` rely on their deployed
policies, not `HasTenantOwnership`, so the ownership save guard doesn't check them.

`ApplyAsync` runs on the context's own connection: in the context's current transaction, or else
in one transaction of its own through the context's execution strategy. A refused statement
therefore leaves every table unchanged. A caller that supplies the transaction owns its end:
commit it before `VerifyAsync`, which connects separately and sees only committed policies, and
roll it back or dispose it when `ApplyAsync` fails or is cancelled. `ApplyAsync` commits a
transaction of its own before it returns. Cancelling no longer applies once that commit begins. A
commit that fails throws `TenantRlsCommitNotConfirmedException`, whose `InnerException` is what the
commit threw: the policies may or may not be deployed, and running `ApplyAsync` again is safe. A
retrying execution strategy repeats a failure before the commit, but not the commit itself. Beside
an ambient `System.Transactions` transaction, `ApplyAsync` throws `InvalidOperationException` before
it sends any SQL, because the policies would not roll back with it. Like every command this package
issues, its statement takes the connection string's `Command Timeout`, not EF's command timeout, and
EF's command interceptors and logging don't see it. Because it drops and creates the
reserved policies, a second run leaves the same catalog state. Each statement locks its table
exclusively until that transaction ends, so run it at deployment, not on every startup under
load. Run it with the
tables' owner after `Migrate`, `EnsureCreated` or a hand-written schema; the tables, policy
columns and exempt roles must exist. It touches no table
the model doesn't select, no other policy on a selected table and no grant. A context that
selects no tables changes nothing. The `gloaming_tenant` and `gloaming_tenant_exempt` policy
names are reserved for the library. Keep event-feed source tables unselected: a
[feed source](../../Gloaming.EventSourcing/Gloaming.EventSourcing.Postgres/README.md#installation-and-write-cost)
must be a table without RLS.

`WithRls` and `WithRlsPolicy` select both runtime setup and the tables `ApplyAsync` deploys. The
interceptor supplies the current transaction's or connection's tenant, without runtime DDL.

**Deploy the script with your own tooling.** `GenerateApplyScript` returns the SQL that
`ApplyAsync` executes, the same text, from the context's model and without a connection. Review
it, keep it in your repository and run it instead of `ApplyAsync`:

```csharp
string script = TenantRowSecurityInventory.GenerateApplyScript(notesContext);
await File.WriteAllTextAsync("policies.sql", script, cancellationToken);
```

```bash
psql --single-transaction --set ON_ERROR_STOP=1 --file policies.sql "$MIGRATION_DATABASE"
```

- Run it in one transaction; it contains no `BEGIN` or `COMMIT`. Statement by statement, a
  table that already had its policy has none between `DROP POLICY` and `CREATE POLICY`, and stays
  that way when a statement in between fails. Its rows are then hidden from everyone under row
  security, not exposed.
- Run it as the owner of the tables; PostgreSQL refuses it for a login that isn't one. Which
  owner or superuser runs it doesn't change what the policies protect: a policy has no owner of
  its own, applies `TO PUBLIC` and, with `FORCE`, covers the table's owner too. But an owner can
  remove policies and row security, so don't make the runtime login an owner in order to run the
  script. The [verifier](#verify-the-deployment) refuses such a login.
- Don't call `GenerateApplyScript` inside a migration. It renders the model of the code that runs
  it, so replaying old migrations on a fresh database would name tables that don't exist yet. Put
  the generated text in `migrationBuilder.Sql`, and generate it again in a new migration when the
  selected tables, their policy columns, the setting or the exempt roles change.
- A table that the model maps without a schema is unqualified in the script and resolves in the
  search path of the session that runs it.
- Run the verifier afterwards, as after `ApplyAsync`. It compares the policies exactly, so a
  policy you edited fails it.

**What deploying from the model costs:**

- `dotnet ef` doesn't write policies into migrations. A script from `dotnet ef migrations script`
  creates the tables but not their policies, unless you added the script above to a migration.
- A table that a migration creates has no RLS until `ApplyAsync` runs, so data that migration
  seeds is written without a policy. A table that already has its policies keeps them while
  `ApplyAsync` replaces them in its transaction.
- Forced row security also covers the table owner, so a runtime login that owns a table stays
  under the policy even when verification is skipped. A data migration that runs after the
  policies exist needs a role that bypasses row security (superuser or `BYPASSRLS`), a migration
  role declared exempt, or the tenant setting per tenant. Run by the owner without one, `UPDATE`
  and `DELETE` affect no rows and still succeed, and an `INSERT` that writes a row fails.
- PostgreSQL refuses to retype or drop a column that a policy uses. A migration that retypes the
  policy column, or moves the policy to another column and drops the old one, drops the policy
  first, only if it exists: on a fresh database every migration runs before the first
  `ApplyAsync`, so the policy isn't there yet.

  ```csharp
  migrationBuilder.Sql("DROP POLICY IF EXISTS gloaming_tenant ON workspace.notes;");
  migrationBuilder.AlterColumn<string>(name: "partition", table: "notes", schema: "workspace",
      maxLength: 200, oldMaxLength: 64);
  ```

  On a table already deployed, RLS stays enabled and forced, so until `ApplyAsync` creates the
  policy again only exempt-role and RLS-bypassing sessions see rows. On a fresh database the
  table has no RLS yet, as above.

- A table the model stops selecting keeps its policies. Two contexts may select different tables
  of one schema, so `ApplyAsync` never removes the policies of a table its model doesn't select.
  Remove them in a migration of your own; on a fresh database, where the table never had
  policies, every statement changes nothing:

  ```sql
  DROP POLICY IF EXISTS gloaming_tenant_exempt ON workspace.notes;
  DROP POLICY IF EXISTS gloaming_tenant ON workspace.notes;
  ALTER TABLE workspace.notes NO FORCE ROW LEVEL SECURITY;
  ALTER TABLE workspace.notes DISABLE ROW LEVEL SECURITY;
  ```

## Verify the deployment

After `ApplyAsync`, at deployment or startup, run the verifier with the restricted
runtime login, once for each context type that selects tables. Each run checks only its own
context's selected tables and declared exempt roles. The context supplies only the model; build it
however the host does:

```csharp
IReadOnlyList<TenantRowSecurityTable> verified =
    await TenantRowSecurityInventory.VerifyAsync(notesContext, runtimeConnection, cancellationToken);

// Or through the runtime login's NpgsqlDataSource, for example one with a password provider.
verified =
    await TenantRowSecurityInventory.VerifyAsync(notesContext, runtimeDataSource, cancellationToken);
```

The data source connects as the runtime login. The verifier opens one connection from it, closes
that connection and never disposes the data source. One built with `NpgsqlSlimDataSourceBuilder`
needs `EnableArrays()`; without it `VerifyAsync` fails with Npgsql's `InvalidCastException`.

Either way the verifier checks the one session it gets, which a pool may have used before. By
default Npgsql resets a connection that returns to its pool, so a role or setting that earlier
code left is gone. So is what `UsePhysicalConnectionInitializer` set, which leaves a new and a
reused connection with different verdicts. With `No Reset On Close=true` the state stays: the
verifier refuses a session left switched to another role or with a tenant setting. A
`search_path` left there moves where a table without a schema in the model resolves, so the
verifier can pass on a protected table of the same name that the application doesn't use; the
returned `TenantRowSecurityTable.Table` carries the schema that was checked. A session that
started before an `ALTER ROLE ... SET` doesn't show it. A pass says nothing about the pool's
other sessions.

For every table selected with `WithRls` or `WithRlsPolicy`, it checks that:

- the table exists and is an ordinary table outside any partition or inheritance tree. A query
  that names a partition, or an inheritance parent or child, applies only that relation's own
  policies, so partitioned tables, partitions and inheritance parents or children fail;
- the policy column exists and has the expected PostgreSQL type;
- RLS is enabled and forced;
- exactly one `gloaming_tenant` policy is permissive `FOR ALL TO PUBLIC` with USING and WITH
  CHECK matching the model's column, setting and policy shape;
- no other permissive policy exists, except the `gloaming_tenant_exempt` policy of a table whose
  model declares [exempt roles](#tenantless-lanes). Restrictive policies only narrow access, so
  they are returned in `RestrictivePolicies` instead of failing.

Catalog checks run in a read-only transaction. In a separate read-write transaction on the same
connection, the verifier creates temporary tables with each supported policy column's deployed
name, type (including length) and collation. It applies the same predicate as `ApplyAsync` and
rolls back all probe DDL. Both phases use `pg_get_expr` under `SET LOCAL search_path = pg_catalog,
pg_temp` and `SET LOCAL quote_all_identifiers = off`, so non-built-in functions, operators and
collations stay qualified, and a temporary table left on the session can't stand in for a catalog.
The resulting expressions must match exactly for both clauses. The verifier also checks policy
catalog dependencies for unexpected operators, including operators the rendered expression doesn't
show. Unqualified tables resolve in the runtime connection's original search path. Use the same
database, login and search path that the application uses. The verifier doesn't know the
[scope](#opt-in-connection-scope), so it accepts a connection string with `No Reset On Close`,
which connection scope refuses when EF opens a connection.

Verify against a writable endpoint, not a hot standby: the probe requires a read-write
transaction even though it only creates temporary objects and rolls them back. The restricted
runtime login must have `TEMPORARY` on the connected database. If the host revokes it from
`PUBLIC`, grant `TEMPORARY` on that database to the runtime login. If a policy column uses a
custom collation, the login also needs `USAGE` on the collation's schema so the probe can
resolve its qualified name. The verifier does not need `CREATE` on any permanent schema. Both
verifier methods read the login from `pg_stat_activity`, so they fail with `PostgresException`
`42501` where `SELECT` on that view is revoked.

The runtime login must connect as itself. The verifier rejects a session that runs as another
role than the one it authenticated as, after `SET ROLE` or `SET SESSION AUTHORIZATION`. It also
rejects `SUPERUSER` and `BYPASSRLS`, which bypass RLS; `REPLICATION`, because physical
replication operates outside row policies; `CREATEROLE`; and the predefined roles
`pg_execute_server_program`, `pg_read_server_files` and `pg_write_server_files`, which
PostgreSQL reserves for trusted administrators. It checks both the
login and every direct or transitive role membership (`pg_has_role(..., 'MEMBER')`), even when a
membership does not confer `INHERIT` or `SET`. PostgreSQL 16 narrowed `CREATEROLE`, but the
verifier rejects role administration on every version because the runtime login does not need it.

The login must not own the connected database, any selected table or that table's schema, or be
a member of their owner roles. PostgreSQL makes the database owner the implicit member of
`pg_database_owner`; database ownership does not itself bypass RLS on separately owned tables, but
confers database administration outside the runtime contract. A schema owner can drop any table in
its schema and grant itself `CREATE` again, so schema ownership fails even when `CREATE` has been
revoked. The login must also have no `CREATE` on the selected tables' schemas and see an empty
setting baseline, such as no `ALTER ROLE ... SET`. It must hold no `TRUNCATE`, `REFERENCES` or
`TRIGGER` on a selected table: row security doesn't govern truncation, triggers or foreign-key
checks, so these would reach other tenants' rows under a correct policy. A privilege held
through any membership or granted to `PUBLIC` counts.

Detected table or role violations are collected in one `InvalidOperationException` naming each
object and rule. A context that selects no tables is refused. If `TEMPORARY` is missing, an
`InvalidOperationException` names the database and privilege, not a table violation. PostgreSQL
errors while executing a probe propagate as `PostgresException`; for example, missing `USAGE`
on a custom collation's schema produces `42501` (insufficient privilege). The probe is rolled
back and verification does not certify the deployment.

The verifier certifies only the tables the model selects. Classifying every table in the
database as selected or deliberately global stays a consumer model test, as do the data grants
(`SELECT`, `INSERT`, `UPDATE`, `DELETE`) that row security governs, other credentials and
functions or views over protected tables.

### In the one storage verification

`AddPostgresTenantRowSecurity<TContext>` also records these checks under `TContext`. The [one call
that verifies a module's registered
storage](../../Gloaming.StorageVerification/README.md#verify-everything-that-is-registered) then
makes them together with the comparison of the module's outbox, inbox and receipt tables:

```csharp
using Gloaming.StorageVerification;

services.AddDbContext<NotesContext>(options => options.UseNpgsql(runtimeConnection));
services.AddPostgresTenantRowSecurity<NotesContext>();
services.AddPostgresOutbox<NotesContext>(new("workspace", "outbox"));

await using var connection = await runtimeDataSource.OpenConnectionAsync(cancellationToken);
await app.Services.VerifyGloamingStorageAsync<NotesContext>(connection, cancellationToken);
```

Every violation is a line of the one exception, beside the differences of the tables:

```text
Gloaming storage verification failed:
- outbox table workspace.outbox: column trace_state is missing; expected text.
- tenant row security of Notes.NotesContext: workspace.notes: policy gloaming_tenant is missing.
```

The call checks the database and the login of the connection that you pass, and compares neither
with the context's own. So pass a connection of the runtime login, to the database and with the
search path that the application uses. A pass on another database says nothing about the
application's. The connection is open, without a transaction, and its role, settings and temporary
tables are the same afterwards.

The call differs from `VerifyAsync` in what it returns: only the name `tenant row security of
Notes.NotesContext`. It names neither the restrictive policies and exempt roles that you should
review, nor the schema in which it found a table that the model maps without one. Call `VerifyAsync`
for those. [`VerifyLaneAsync`](#tenantless-lanes) also stays a call of its own.

The call reads the tables from the context's model, and only a context can build its model. So it
creates `TContext` from the service provider, in a scope of its own that ends before the checks. It
opens no connection of that context. No tenant is current in that scope. The call throws
`InvalidOperationException`, which names the context and holds the cause as its inner exception,
when:

- the context needs a tenant to be created, in its constructor, `OnConfiguring` or
  `OnModelCreating`. Read the tenant in a member that the query filter uses, such as
  `RequiredPartition` under [Setup once](#setup-once), and not earlier;
- the context is not in the service provider, because the application only builds it by hand, as for
  [same-tenant adoption](#same-tenant-adoption). Add it with `AddDbContext`, with the options that
  decide its model;
- the context is pooled or comes from a singleton factory, and the provider validates scopes. Row
  security [doesn't support](#limits-and-consumer-obligations) either.

While that is so, the one call fails for that store key, and so does the form without a type
argument. If you can't change the context, verify it with `VerifyAsync` and the module's tables with
the methods of their storage packages. The call also refuses a context that selects no tables, as
`VerifyAsync` does, and a schema, table or policy column whose name is longer than 63 UTF-8 bytes.

A model that differs between tenants, through an `IModelCacheKeyFactory`, is verified only as it is
without a tenant. Call `VerifyAsync` with a context of each tenant instead.

## Tenantless lanes

Some work deliberately crosses tenants: global maintenance, transport relays, a privileged
transfer. A lane gives that work its own DbContext type and its own login, and its only
database authority is a deployed policy that names an exempt role.

**Declare the exempt role on the tenant context**, which keeps ownership, migrations and
policies:

```csharp
modelBuilder.HasRlsSetting("consumer.tenant_id");
accounts.HasTenantOwnership(row => row.TenantId, () => RequiredTenant, "TenantScope")
    .WithRls(exemptRoles: ["accounts_lane"]);
```

`WithRlsPolicy` takes the same optional `exemptRoles`. Exempt roles are unquoted lowercase
PostgreSQL role names, each listed once; `public`, `none` and `pg_` roles are refused, because
PostgreSQL treats even a quoted `"public"` in a policy's role list as `PUBLIC`. Besides
`gloaming_tenant`, [`ApplyAsync`](#deploy-policies-apply-then-verify) then creates a second
permissive policy from the declaration:

```sql
CREATE POLICY gloaming_tenant_exempt ON "workspace"."accounts" FOR ALL TO "accounts_lane"
    USING (true) WITH CHECK (true);
```

PostgreSQL combines permissive policies with OR, so a session that holds the exempt role's
privileges reads and writes every row, and every other session still gets only
`gloaming_tenant`. The roles must exist when `ApplyAsync` runs. Removing the declaration's last
exempt role drops the exempt policy on the next run.

**Map the lane** as a distinct context type over the same tables, without ownership or tenant
selection, and exclude its tables from migrations so the tenant context stays the only schema
owner. It is an ordinary context on the lane's connection string: Gloaming installs nothing on
it, and it sets no tenant setting. A lane reads every tenant's rows, so refuse tenant-selected
operations in its constructor. The check runs when the container builds the context, so
establish the tenancy context before resolving the lane:

```csharp
internal sealed class AccountsLane : DbContext
{
    public AccountsLane(DbContextOptions<AccountsLane> options, ITenantContextAccessor tenancy)
        : base(options)
    {
        if (tenancy.Current.Tenant is not null) // Current also throws when uninitialized.
            throw new InvalidOperationException("AccountsLane requires TenantContext.Tenantless().");
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
        modelBuilder.Entity<Account>()
            .ToTable("accounts", "workspace", table => table.ExcludeFromMigrations());
}

services.AddDbContext<AccountsLane>(options => options.UseNpgsql(laneConnection));
```

The consumer binds `laneConnection`; Gloaming takes no connection name and owns no connection
string. Every lane operation establishes `TenantContext.Tenantless()`:

```csharp
tenancy.Initialize(TenantContext.Tenantless());
var all = await lane.Accounts.ToListAsync(cancellationToken); // Every tenant's rows.
```

Keep `HasTenantOwnership`, `WithRls` and `WithRlsPolicy` out of the lane's model, and don't register
`AddPostgresTenantRowSecurity` for it or install `UseRls` on it. Gloaming doesn't check the lane's
model, options or tenancy. Tenant contexts are unchanged. Their filters and validators still require
a tenant and fail on a tenantless context, so lanes don't loosen ordinary ownership.

**Provision** a separate lane login that inherits the exempt role, and grant data privileges
to the role:

```sql
CREATE ROLE accounts_lane NOLOGIN;
GRANT USAGE ON SCHEMA workspace TO accounts_lane;
GRANT SELECT, INSERT, UPDATE, DELETE ON workspace.accounts TO accounts_lane;
CREATE ROLE accounts_lane_login LOGIN PASSWORD '...' INHERIT;
GRANT accounts_lane TO accounts_lane_login;
```

**Verify the lane login** at deployment or startup, with the connection string the lane
context uses, beside [`VerifyAsync`](#verify-the-deployment) for the tenant context:

```csharp
await TenantRowSecurityInventory.VerifyLaneAsync(laneConnection, "accounts_lane", cancellationToken);

// Or through the lane login's NpgsqlDataSource.
await TenantRowSecurityInventory.VerifyLaneAsync(laneDataSource, "accounts_lane", cancellationToken);
```

It refuses an unsupported role name with `ArgumentException` before connecting. It connects
as the lane login and collects every violation in one `InvalidOperationException`:

- the session runs as another role than the one it authenticated as, after `SET ROLE` or
  `SET SESSION AUTHORIZATION`. Grant the exempt role to the lane login with `INHERIT` instead of
  switching to it;
- the login is a superuser or has `BYPASSRLS`. Either skips row security on every table, so the
  exempt policy wouldn't be the lane's authority;
- the exempt role doesn't exist;
- the login doesn't hold the role's privileges (`pg_has_role(current_user, role, 'USAGE')`,
  which is how PostgreSQL applies `TO <role>` policies), for example because it was granted the
  role without `INHERIT` or not at all.

Nothing checks the lane's login after that. A lane on a login without the role fails closed
without naming the cause: under the provisioning above it gets PostgreSQL's permission errors,
and a login with data grants of its own, such as the runtime login, reads no rows, has its
writes rejected by `gloaming_tenant` and, as an outbox relay, returns `NoWork` on every call.
A change to a lane login after verification also goes undetected until the next verification:
losing the role fails closed as above, while gaining `SUPERUSER` or `BYPASSRLS` skips row
security on every table. Verify again after changing lane logins.

The ordinary runtime login must not be an exempt role or a member of one in any way; a login
that isn't a member can't `SET ROLE` to it. The [verifier](#verify-the-deployment) checks only
the exempt roles this context's model declares. It reports each table's deployed exempt roles
in `TenantRowSecurityTable.ExemptRoles` and fails when:

- a declared exempt policy is missing, isn't permissive `FOR ALL` to exactly the declared
  roles, or has clauses other than PostgreSQL's rendering of `true`. The expected clauses are
  rendered on the same temporary probe tables as `gloaming_tenant`;
- a table whose model declares no exempt roles has a `gloaming_tenant_exempt` policy, which
  is then just another permissive policy;
- the runtime login is a declared exempt role or a member of one, directly or transitively,
  even without `INHERIT` or `SET`.

Run it with the runtime connection string the tenant contexts use. If a host configures a
tenant context with the lane login, verifying that connection string fails, because the lane
login is a member of the exempt role. Gloaming doesn't otherwise detect that
misconfiguration, under which the exempt policy would show that context every tenant's rows.

**Limits.** Lane code is privileged maintenance. It validates no ownership, so it must set
ownership explicitly, and it is the only place a tenant transfer can happen. The lane verifier
checks the one session it gets: a `SET ROLE` the lane's code issues later isn't detected.
Event-feed tables stay outside tenant row security; lanes don't change that.

## Limits and consumer obligations

Consumer obligations:

- Use separate migration authority and a restricted runtime login: no owner, superuser or
  `BYPASSRLS`, no privileged memberships, schema `CREATE` or policy-altering rights. After
  every migration, [apply and verify](#deploy-policies-apply-then-verify) with those two
  logins; runtime setup alone neither deploys nor certifies policies and roles.
- Audit the tables the model doesn't select yourself. Permission and grant checks within a
  tenant remain consumer-owned.
- Register `AddPostgresTenantRowSecurity` for the context type that EF builds, and call `UseRls` on
  options you build by hand; `UseRls` fails without the registration. Without the interceptor
  nothing sets the tenant or guards commands. A save then names the missing registration only where
  [the save coordinator is
  installed](../../Gloaming.EntityFrameworkCore/README.md#saves-that-no-guard-checks); Gloaming
  doesn't detect the omission in reads or on options built by hand without the call. Under the
  deployed policies the restricted login then reads no rows, the database refuses its inserts, and
  its updates and deletes match no row. A login that bypasses row security isn't protected by it at
  all.
- Use scoped DbContext options built with the operation's provider and, in connection scope,
  reset-enabled Npgsql.
- Direct ADO.NET commands are not intercepted: use the initialized native transaction or
  connection and do not alter its setting or lifetime behind EF.

Not supported:

- DbContext pooling and singleton or cross-operation options.
- Ambient transactions, including ones enlisted with `Database.EnlistTransaction`, and adopted
  transactions other than [same-tenant adoption](#same-tenant-adoption). An already-open
  connection is supported when this context begins the transaction or adopts an owner's
  transaction.
- Connection scope behind transaction-mode or statement-mode external poolers: they would
  carry the session setting to other clients, and Gloaming cannot detect them.
- Unproven, with no support guarantee: other transaction interceptors that replace or alter
  setup, provider failover or execution-strategy recovery, and external transaction poolers
  with transaction-local setup, which have no real proxy proof.

This is tenant isolation, not tenant authentication. A credential holder can forge the mutable
custom setting. Membership admission, within-tenant permissions, ownership stamping, tenant
transfer and relationship enforcement stay with the consumer. Global/transport work needs a
separately authorized [lane](#tenantless-lanes).

PostgreSQL checks unique, primary-key and foreign-key constraints against every row whatever the
policies, so a write can reveal that a hidden row with the same key exists. PostgreSQL also
refuses `COPY FROM` into a table with row security in effect.

## Consumer and proofs

These consumers and PostgreSQL proofs run without Wholesale, Access or HTTP dependencies.

Consumers:

- [Text-owned notes](../tests/PersistencePostgres.Tests/ConsumerDatabase.cs)
- [Mixed `uuid` and text ledger](../tests/PersistencePostgres.Tests/LedgerDatabase.cs)
- [Adopting journal](../tests/PersistencePostgres.Tests/JournalDatabase.cs)
- [Audit history](../tests/PersistencePostgres.Tests/AuditHistoryDatabase.cs)
- [Lane](../tests/PersistencePostgres.Tests/LaneDatabase.cs)
- [Policy and role provisioning](../tests/PersistencePostgres.Tests/ProofDatabase.cs)

Proofs:

- [Text ownership](../tests/PersistencePostgres.Tests/RowSecurityTests.cs) and
  [`uuid` ownership](../tests/PersistencePostgres.Tests/UuidRowSecurityTests.cs)
- [Declarations](../tests/PersistencePostgres.Tests/DeclarationTests.cs) and
  [mapping boundaries](../tests/PersistencePostgres.Tests/MappingBoundaryTests.cs)
- [Nested relational](../tests/PersistencePostgres.Tests/RelationalRowSecurityTests.cs) and
  [JSON](../tests/PersistencePostgres.Tests/JsonRowSecurityTests.cs) complex values
- [Search-path shadows](../tests/PersistencePostgres.Tests/SearchPathTests.cs)
- [Connection scope and pool isolation](../tests/PersistencePostgres.Tests/ConnectionScopeTests.cs),
  on both Npgsql reset paths
- [Same-tenant adoption](../tests/PersistencePostgres.Tests/AdoptionTests.cs)
- [Policy deployment and the migration recipes](../tests/PersistencePostgres.Tests/ApplyTests.cs)
- [Verifier](../tests/PersistencePostgres.Tests/InventoryTests.cs) and
  [its rules](../tests/PersistencePostgres.Tests/RlsRulesTests.cs)
- [Row security in the one storage
  verification](../tests/PersistencePostgres.Tests/RegisteredRowSecurityTests.cs), and [together
  with an outbox](../../../tests/StorageComposition.IntegrationTests/RowSecurityStorageTests.cs)
- [Lanes](../tests/PersistencePostgres.Tests/LaneTests.cs) and
  [lane declarations](../tests/PersistencePostgres.Tests/LaneDeclarationTests.cs)

Run from the repository root:

```bash
dotnet test --project src/Gloaming.Persistence/tests/PersistencePostgres.Tests/PersistencePostgres.Tests.csproj
```

Use the [development guide](../../../docs/development.md) for containers.
The [Wholesale Sales HTTP composition](../../../samples/Wholesale/Api/README.md#restricted-logins-and-sales-row-security)
adopts this capability for its finite table set with restricted credentials. Applications
select it per host; the package installs nothing by default.
