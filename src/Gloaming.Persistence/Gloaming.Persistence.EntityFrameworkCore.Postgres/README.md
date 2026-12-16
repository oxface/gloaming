# Gloaming.Persistence.EntityFrameworkCore.Postgres

Optional PostgreSQL RLS context for tenant-owned tables: transaction-local by default, with
opt-in connection scope for commands outside a transaction and same-tenant adoption of another
selected context's transaction. It reads the already established Gloaming Tenancy
scope. Core Tenancy and ownership remain independent of this package, PostgreSQL and consumer
Access/FGA policy.

[ADR 0041](../../../docs/adr/0041-postgres-tenant-row-security-scope.md) records the decisions
behind this contract.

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
single tables with unconverted `string` ownership on PostgreSQL `text` or `character varying`
(`varchar`), or unconverted `Guid` ownership on `uuid`. Blank-padded `character` remains
unsupported; exact trailing spaces distinguish keys. Named EF filters, ownership concurrency and
tracked-write validation stay in place. Static model validation is cached per completed
model; tenant values and services are resolved from the runtime scope.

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
describe verified shapes and consumer migration obligations. The
[restricted relational proof](../tests/PersistencePostgres.Tests/RelationalRowSecurityTests.cs) exercises
nested-only writes, guard rejection, database isolation without the guard, commit and rollback.
The adapter shares the base package's table/graph classifier and checks selected completed
models even when only a dependent entry changes. An owned dependent's separate table is
not protected by declaring a policy only on its owner's table; such graphs remain rejected.
Ordinary independently mapped relationship rows remain consumer-owned and need their own
ownership declarations, tenant-bearing relationships and policy deployment where selected.

Register the capability and install its native interceptor:

```csharp
services.AddTenantOwnershipValidation<NotesContext, string>(db => db.RequiredPartition);
services.AddPostgresTenantRowSecurity<NotesContext>();
services.AddDbContext<NotesContext>((provider, options) =>
    options.UseNpgsql(runtimeConnection).UseRls<NotesContext>(provider));
```

`UseRls` installs one scoped interceptor implementing EF's transaction, connection and command
interfaces. It also installs the save coordinator, so a separate
`ConfigureGloamingCapabilities` call is unnecessary here. Registration and installation are
idempotent. The registration's optional `scope` defaults to `RlsScope.Transaction`; see
[connection scope](#opt-in-connection-scope) for `RlsScope.TransactionOrConnection`. It applies
to every context of that type, and a repeated registration keeps the first value. A selected
context may also join another selected context's transaction through
[same-tenant adoption](#same-tenant-adoption). There is no general
native-interceptor registry or connection-lease state machine. Runtime state is per operation
scope: connection-scope sessions, the open transactions selected contexts began, adopter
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
table uses the context's one setting and,
like `WithRls`, selects the context for runtime setup, so a context whose only selected tables
are policy-only also fails closed on reads without a transaction unless it opts in to
[connection scope](#opt-in-connection-scope). `ApplyAsync` [deploys its policy](#deploy-policies-apply-then-verify)
for the column type the property maps to.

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
Setup and the [adoption check](#same-tenant-adoption) call `pg_catalog.current_setting`
and `pg_catalog.set_config` by schema-qualified name, and the check compares under
`pg_catalog."C"`, so a function or collation of the same name earlier on the search path can't
take their place; the [search-path proofs](../tests/PersistencePostgres.Tests/SearchPathTests.cs) shadow
each. Their comparison operators still resolve through the search path, so keep schemas where
untrusted roles can create objects off the runtime role's search path.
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

## Opt-in connection scope

A context type whose reads run outside a transaction can opt in at registration:

```csharp
services.AddPostgresTenantRowSecurity<NotesContext>(RlsScope.TransactionOrConnection);
services.AddDbContext<NotesContext>((provider, options) =>
    options.UseNpgsql(runtimeConnection).UseRls<NotesContext>(provider));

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
- Ambient transactions and `NoResetOnClose` stay rejected; an ambient transaction or an unsafe
  pool mode fails at the open. A System.Transactions transaction enlisted with
  `Database.EnlistTransaction` counts as ambient: once it is enlisted, commands on the
  initialized connection are rejected. Adopted transactions follow
  [same-tenant adoption](#same-tenant-adoption).

Pool isolation relies on Npgsql's reset-on-close. When a pooled connection closes, Npgsql queues
`DISCARD ALL`, or its prepared-statement-preserving reset when automatic preparation is on, and
sends it before the next lease's first statement. Together with the empty-baseline refusal, a
reused physical connection either starts clean or fails setup; it never inherits another
tenant. The session value does remain on the idle backend until the next lease. The interceptor
sends no `RESET` on close, and Gloaming makes no promise to discard a physical connection whose
reset fails. The [connection-scope proofs](../tests/PersistencePostgres.Tests/ConnectionScopeTests.cs)
interleave tenants, tenantless and unselected contexts on one pooled backend and assert
`pg_backend_pid` reuse and the setting after each close, including after cancelled commands and
cancelled setup.

## Same-tenant adoption

Two selected contexts that share one setting and one connection can write atomically. The
owning context begins the transaction as usual; the adopting context joins that open
transaction with EF's `UseTransaction`. Adoption is bound to the owner's transaction
lifetime, which Gloaming observes from begin to commit, rollback or dispose.

A typical case is a module writer that records its own rows in the same atomic write as the
module that owns the operation. It receives the owning context's open transaction, builds its
own context on that connection and adopts the transaction. Register the adopting type at
startup, along with the owning type's usual registration:

```csharp
services.AddPostgresTenantRowSecurity<JournalContext>();
services.AddTenantOwnershipValidation<JournalContext, string>(db => db.RequiredPartition);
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

Build the adopting context's options with `UseRls` and the owner's operation provider, like any
other selected context. Options built with `UseNpgsql(connection)` alone skip the interceptor,
so they have neither the adoption check nor the command guard; that setup is unsupported.
There is no opt-in: the checks below decide every `UseTransaction` on a selected context.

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
- an owner transaction that was committed, rolled back or disposed;
- ambient transactions and `NoResetOnClose`.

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

- Only the owner ends the transaction; ending it any other way is unsupported. Gloaming
  observes the lifetime through EF and refuses only the bound adopting context's commit and
  rollback. Commit, roll back and dispose the transaction only through the owner, never
  directly on the native transaction, with transaction-control SQL, through a context built
  without `UseRls` or through a context without a selected entity; Gloaming doesn't reject
  those. A selected context built with another operation scope's provider can't adopt the
  transaction at all.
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

The [adoption proofs](../tests/PersistencePostgres.Tests/AdoptionTests.cs) commit and roll back both
contexts' writes together under their policies and reject the adopting context's commit and
rollback, also under the owner's transaction id. They exercise sync and async adoption and every
rejection above, roll back a savepoint in the adopting context, and cancel adoption before and
during the check. They end the owner's transaction by commit, rollback and dispose, reuse the
native object for a new owner or caller transaction, and show that the retained adopting
context's saves, queries, savepoints, commit and rollback are rejected while the replacement
stays usable.

## Deploy policies: apply, then verify

Policies are deployed from the model, not written into migrations. Deployment is one step of
two calls, after the migrations are applied: `ApplyAsync` on a context connected as the migration
authority, then the [verifier](#verify-the-deployment) with the restricted runtime login.

```csharp
// The same context type, so the same selected model, on the migration connection and without
// UseRls: its interceptor needs an operation tenant, and deployment runs no tenant query, so
// the tenancy context is never initialized.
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
policy with both clauses. For a `text` or `character varying` column:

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

A missing or empty setting denies every row and rejects writes. A tenant that is not a `Guid`
fails the cast on the first protected statement, which aborts the transaction.

One setting may protect both `uuid`-owned tables and `text`-policy tables, such as an audit
`tenant_key`. The `uuid` policy matches any spelling of the same `Guid`; the `text` policy
matches only the exact string, so rows under another spelling are hidden, not leaked. Admit one
spelling per tenant, for example `Guid.ToString("D")`, and write exactly that value to
text-policy columns. The ownership save validator takes one key type per context
(`AddTenantOwnershipValidation<TContext, Guid>`); text-policy tables declared with
`WithRlsPolicy` rely on their deployed policies, not `HasTenantOwnership`.

`ApplyAsync` runs on the context's own connection: in the context's current transaction, or else
in one transaction of its own through the context's execution strategy. A refused statement
therefore leaves every table unchanged. A caller that supplies the transaction owns its end:
commit it before `VerifyAsync`, which connects separately and sees only committed policies, and
roll it back or dispose it when `ApplyAsync` fails or is cancelled. `ApplyAsync` commits a
transaction of its own before it returns. Like every command this package issues, its statement
takes the connection string's `Command Timeout`, not EF's command timeout, and EF's command
interceptors and logging don't see it. Because it drops and creates the
reserved policies, a second run leaves the same catalog state. Each statement locks its table
exclusively until that transaction ends, so run it at deployment, not on every startup under
load. Run it with the
tables' owner after `Migrate`, `EnsureCreated` or a hand-written schema; the tables, policy
columns and exempt roles must exist. It touches no table
the model doesn't select, no other policy on a selected table and no grant. A context that
selects no tables changes nothing. The `gloaming_tenant` and `gloaming_tenant_exempt` policy
names are reserved for the library. Keep event-feed source tables unselected: a
[feed source](../../Gloaming.EventSourcing/Gloaming.EventSourcing.EntityFrameworkCore.Postgres/README.md)
must be a table without RLS.

`WithRls` and `WithRlsPolicy` select both runtime setup and the tables `ApplyAsync` deploys. The
interceptor supplies the current transaction's or connection's tenant, without runtime DDL.

**What deploying from the model costs:**

- Policies are not in migration scripts. A script from `dotnet ef migrations script` creates the
  tables but not their policies; this section and the
  [apply proofs](../tests/PersistencePostgres.Tests/ApplyTests.cs) show the policies `ApplyAsync`
  creates.
- A table that a migration creates has no RLS until `ApplyAsync` runs, so data that migration
  seeds is written without a policy. A table that already has its policies keeps them while
  `ApplyAsync` replaces them in its transaction.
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
  of one schema, as the two optional Wholesale Sales profiles do, so `ApplyAsync` never removes
  the policies of a table its model doesn't select. Remove them in a migration of your own; on a
  fresh database, where the table never had policies, every statement changes nothing:

  ```sql
  DROP POLICY IF EXISTS gloaming_tenant_exempt ON workspace.notes;
  DROP POLICY IF EXISTS gloaming_tenant ON workspace.notes;
  ALTER TABLE workspace.notes NO FORCE ROW LEVEL SECURITY;
  ALTER TABLE workspace.notes DISABLE ROW LEVEL SECURITY;
  ```

The [apply proofs](../tests/PersistencePostgres.Tests/ApplyTests.cs) deploy text, `uuid`,
policy-only, exempt-role and unqualified tables that the verifier then certifies. They show that
a second run changes nothing, that drifted reserved policies are rebuilt while the consumer's own
policies stay, that a model change moves each selected table's policies, that the context's
transaction is used, that a refused statement leaves every table unchanged and that retyping a
policy column needs its policy dropped first. Both migration recipes above run on a fresh
database and on a deployed one, before the next `ApplyAsync` and verification.

## Verify the deployment

After `ApplyAsync`, at deployment or startup, run the verifier with the restricted
runtime login, once for each context type that selects tables. Each run checks only its own
context's selected tables and declared exempt roles. The context supplies only the model; build it
however the host does:

```csharp
IReadOnlyList<TenantRowSecurityTable> verified =
    await TenantRowSecurityInventory.VerifyAsync(notesContext, runtimeConnection, cancellationToken);
```

For every table selected with `WithRls` or `WithRlsPolicy`, it checks that the table and policy
column exist, the column has the expected PostgreSQL type, RLS is enabled and forced, and
exactly one `gloaming_tenant` policy is permissive `FOR ALL TO PUBLIC` with USING and WITH CHECK
matching the model's column, setting and policy shape. Catalog checks run in a read-only
transaction. In a separate read-write transaction on the same connection, the verifier creates
temporary tables with each supported policy column's deployed name, type (including length)
and collation. It applies the same predicate as `ApplyAsync` and rolls back all
probe DDL. Both phases use `pg_get_expr` under `SET LOCAL search_path = pg_catalog`, so
non-built-in functions, operators and collations stay qualified. The resulting expressions
must match exactly for both clauses. The verifier also checks policy catalog dependencies for
unexpected operators, including operators the rendered expression doesn't show. Other
permissive policies fail verification, except the `gloaming_tenant_exempt` policy of a table
whose model declares [exempt roles](#tenantless-lanes); restrictive policies are returned in
`RestrictivePolicies`.
Unqualified tables resolve in the runtime connection's original search path. Use the same
database, login and search path that the application uses.

Verify against a writable endpoint, not a hot standby: the probe requires a read-write
transaction even though it only creates temporary objects and rolls them back. The restricted
runtime login must have `TEMPORARY` on the connected database. If the host revokes it from
`PUBLIC`, grant `TEMPORARY` on that database to the runtime login. If a policy column uses a
custom collation, the login also needs `USAGE` on the collation's schema so the probe can
resolve its qualified name. The verifier does not need `CREATE` on any permanent schema.

The runtime login must connect as itself, not switch roles with `SET ROLE`. The verifier rejects
`SUPERUSER`, `BYPASSRLS`, `CREATEROLE`, `REPLICATION` and the predefined roles
`pg_execute_server_program`, `pg_read_server_files` and `pg_write_server_files`. It checks both the
login and every direct or transitive role membership (`pg_has_role(..., 'MEMBER')`), even when a
membership does not confer `INHERIT` or `SET`. PostgreSQL 16 narrowed `CREATEROLE`, but the
verifier rejects role administration on every version because the runtime login does not need it.

The login must not own the connected database, any selected table or that table's schema, or be
a member of their owner roles. PostgreSQL makes the database owner the implicit member of
`pg_database_owner`; database ownership does not itself bypass RLS on separately owned tables, but
confers database administration outside the runtime contract. A schema owner can drop any table in
its schema and grant itself `CREATE` again, so schema ownership fails even when `CREATE` has been
revoked. The login must also have no `CREATE` on the selected tables' schemas and see an empty
setting baseline, such as no `ALTER ROLE ... SET`.
Detected table or role violations are collected in one `InvalidOperationException` naming each
object and rule. A context that selects no tables is refused. If `TEMPORARY` is missing, an
`InvalidOperationException` names the database and privilege, not a table violation. PostgreSQL
errors while executing a probe propagate as `PostgresException`; for example, missing `USAGE`
on a custom collation's schema produces `42501` (insufficient privilege). The probe is rolled
back and verification does not certify the deployment.

The verifier certifies only the tables the model selects. Classifying every table in the
database as selected or deliberately global stays a consumer model test, as do grants, other
credentials and functions or views over protected tables.

## Tenantless lanes

Some work deliberately crosses tenants: global maintenance, transport relays, a privileged
transfer. A lane gives that work its own DbContext type and its own login, and its only
database authority is a deployed policy that names an exempt role. It doesn't rely on
`BYPASSRLS`, which applies to every table in the database and can't be audited per table.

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
owner:

```csharp
internal sealed class AccountsLane(DbContextOptions<AccountsLane> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
        modelBuilder.Entity<Account>()
            .ToTable("accounts", "workspace", table => table.ExcludeFromMigrations());
}

services.AddPostgresRowSecurityLane<AccountsLane>(exemptRole: "accounts_lane");
services.AddDbContext<AccountsLane>((provider, options) =>
    options.UseNpgsql(laneConnection).UseRlsLane<AccountsLane>(provider));
```

The registration's exempt role applies to every lane context of that type; a repeated
registration keeps the first role. The consumer binds `laneConnection`; Gloaming takes no
connection name and owns no connection string. Every lane operation establishes
`TenantContext.Tenantless()`:

```csharp
tenancy.Initialize(TenantContext.Tenantless());
var all = await lane.Accounts.ToListAsync(cancellationToken); // Every tenant's rows.
```

`UseRlsLane` installs one scoped interceptor, the lane counterpart of `UseRls`. It sets no
tenant setting. On each connection EF opens and each transaction the lane begins, it runs one
query and refuses the login unless `current_user` holds the exempt role's privileges
(`pg_has_role(current_user, role, 'USAGE')`, which is how PostgreSQL applies `TO <role>`
policies) and is neither a superuser nor `BYPASSRLS`. It then records that open connection
until it leaves the Open state, as connection scope does. Commands on any other connection are
rejected, including a connection the caller supplied already open, until the lane begins a
transaction on it. A login that doesn't hold the role therefore fails at the open instead of
silently reading nothing or having its writes rejected under the tenant policy. A failed
verification closes the connection or disposes the transaction before returning. A failed
transaction check also withdraws the connection's earlier record, so its later commands are
rejected too.

The lane also refuses, at the first open, transaction or command:

- a model with any `HasTenantOwnership` declaration or any `WithRls`/`WithRlsPolicy`
  selection. An ownership filter on such a model already throws `TenantRequiredException`
  before any connection opens;
- a selected tenant, or an uninitialized tenancy context, so a tenant request scope can't use
  a lane by accident;
- `UseRls` on the same context type, in either installation order.

Tenant contexts are unchanged. Their filters and validators still require a tenant and fail on
a tenantless context, so lanes don't loosen ordinary ownership.

**Provision** a separate lane login that inherits the exempt role, and grant data privileges
to the role:

```sql
CREATE ROLE accounts_lane NOLOGIN;
GRANT USAGE ON SCHEMA workspace TO accounts_lane;
GRANT SELECT, INSERT, UPDATE, DELETE ON workspace.accounts TO accounts_lane;
CREATE ROLE accounts_lane_login LOGIN PASSWORD '...' INHERIT;
GRANT accounts_lane TO accounts_lane_login;
```

The ordinary runtime login must not be a member of an exempt role in any way. A login that
isn't a member can't `SET ROLE` to it. The [verifier](#verify-the-deployment) reports each
table's deployed exempt roles in `TenantRowSecurityTable.ExemptRoles` and fails when:

- a declared exempt policy is missing, isn't permissive `FOR ALL` to exactly the declared
  roles, or has clauses other than PostgreSQL's rendering of `true`. The expected clauses are
  rendered on the same temporary probe tables as `gloaming_tenant`;
- a table whose model declares no exempt roles has a `gloaming_tenant_exempt` policy, which
  is then just another permissive policy;
- the runtime login is a member of a declared exempt role, directly or transitively, even
  without `INHERIT` or `SET`, or is that role.

Run it with the runtime connection string the tenant contexts use. If a host configures a
tenant context with the lane login, verifying that connection string fails, because the lane
login is a member of the exempt role. Gloaming doesn't otherwise detect that
misconfiguration, under which the exempt policy would show that context every tenant's rows.

**Limits.** Lane code is privileged maintenance. It validates no ownership, so it must set
ownership explicitly, and it is the only place a tenant transfer can happen. As with `UseRls`,
direct ADO.NET commands aren't intercepted, a `SET ROLE` behind EF isn't detected, and
DbContext pooling is unsupported. Event-feed tables stay outside tenant row security; lanes
don't change that.

## Limits and consumer obligations

Use separate migration authority and a restricted runtime login: no owner/superuser/BYPASSRLS,
privileged memberships, schema CREATE or policy-altering rights. After every migration,
[apply and verify](#deploy-policies-apply-then-verify) with those two logins; runtime setup alone
neither deploys nor certifies policies and roles. Audit the tables the model doesn't select
yourself.
Missing/empty settings deny rows and reject inserts under the matching policies.
Permission/grant checks within a tenant remain consumer-owned.

Use scoped, unpooled DbContext options and ordinary reset-enabled Npgsql.
An already-open connection is supported when this context begins the transaction, or when it
adopts an open owner transaction from its operation scope with same-tenant adoption. Other
adopted transactions and ambient transactions, including ones enlisted with
`Database.EnlistTransaction`, are rejected;
DbContext pooling, singleton/cross-operation options, other transaction interceptors
replacing/altering setup, and provider failover/execution-strategy recovery have no support
guarantee. External transaction poolers need a separate real
proxy proof; transaction-local lifetime alone is not a tested deployment guarantee. Connection
scope is unsupported behind transaction-mode or statement-mode external poolers: they would
carry the session setting to other clients, and Gloaming cannot detect them.

Direct ADO.NET commands are not intercepted: use the initialized native transaction or
connection and do not alter its setting or lifetime behind EF. A credential holder can forge
the mutable custom GUC.
This is tenant isolation, not tenant authentication, membership admission, within-tenant
permissions, ownership stamping, tenant transfer or relationship enforcement. Global/transport
work needs a separately authorized [lane](#tenantless-lanes).

Both capability registration and `UseRls` installation are required. Missing registration fails
at options installation; a selected save detects missing `UseRls`. Omitting all interception can
bypass application checks, so it is unsupported setup rather than a certified failure mode.

## Consumer and proofs

[Independent consumer](../tests/PersistencePostgres.Tests/ConsumerDatabase.cs),
[mixed uuid/text consumer](../tests/PersistencePostgres.Tests/LedgerDatabase.cs),
[adopting consumer](../tests/PersistencePostgres.Tests/JournalDatabase.cs),
[audit history consumer](../tests/PersistencePostgres.Tests/AuditHistoryDatabase.cs),
[lane consumer](../tests/PersistencePostgres.Tests/LaneDatabase.cs),
[policy/role provisioning](../tests/PersistencePostgres.Tests/ProofDatabase.cs) and PostgreSQL proofs for
[text](../tests/PersistencePostgres.Tests/RowSecurityTests.cs) and
[uuid](../tests/PersistencePostgres.Tests/UuidRowSecurityTests.cs) ownership,
[connection scope](../tests/PersistencePostgres.Tests/ConnectionScopeTests.cs),
[policy deployment](../tests/PersistencePostgres.Tests/ApplyTests.cs),
[same-tenant adoption](../tests/PersistencePostgres.Tests/AdoptionTests.cs),
[lanes](../tests/PersistencePostgres.Tests/LaneTests.cs) and the
[verifier](../tests/PersistencePostgres.Tests/InventoryTests.cs) exercise this without
Wholesale, Access or HTTP dependencies. Run from the repository root:

```bash
dotnet test --project src/Gloaming.Persistence/tests/PersistencePostgres.Tests/PersistencePostgres.Tests.csproj
```

Use the [development guide](../../../docs/development.md) for containers.
The [Wholesale Sales HTTP composition](../../../samples/Wholesale/Api/README.md#restricted-logins-and-sales-row-security)
adopts this capability for its finite table set with restricted credentials. Applications
select it per host; the package installs nothing by default.
