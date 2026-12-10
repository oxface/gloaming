# Gloaming.Persistence.EntityFrameworkCore.Postgres

Optional PostgreSQL RLS context for tenant-owned tables: transaction-local by default, with
opt-in connection scope for commands outside a transaction. It reads the already established
Gloaming Tenancy scope. Core Tenancy and ownership remain independent of this package,
PostgreSQL and consumer Access/FGA policy.

[ADR 0041](../../../docs/adr/0041-postgres-tenant-row-security-scope.md) records this
transaction-local contract and the extensions accepted for v0.4.0. uuid ownership (G1),
policy-only tables and the deployed-policy verifier (G2a), opt-in connection scope (G3,
variant A) and tenantless lanes with exempt-role policies (G5) are implemented and described
below. The other extensions, same-tenant adoption and policy scaffolding, are not yet; until
they ship, this README describes the current behavior, including the statements below that the
ADR reverses.

## Setup once

Keep ordinary ownership filtering/validation and select the protected tables:

```csharp
notes.HasTenantOwnership(
        row => row.Partition,
        () => RequiredPartition,
        "PartitionScope")
    .WithRls(settingName: "consumer.partition_key");
```

`RequiredPartition` reads the same operation's
`ITenantContextAccessor.Current.RequireTenant().Value`. One context uses one explicit,
qualified lowercase setting name. Supported mappings are ordinary unshared single tables
with unconverted `string` ownership on PostgreSQL `text` or `character varying` (`varchar`),
or unconverted `Guid` ownership on `uuid`. Blank-padded `character` remains unsupported;
exact trailing spaces distinguish keys. Named EF filters, ownership concurrency and
tracked-write validation stay in place. Static model validation is cached per completed
model; tenant values and services are resolved from the runtime scope.

For `Guid` ownership, parse the operation tenant in the key expression:

```csharp
internal Guid RequiredTenant => Guid.Parse(tenancy.Current.RequireTenant().Value);

ledger.HasTenantOwnership(row => row.TenantId, () => RequiredTenant, "TenantScope")
    .WithRls(settingName: "consumer.tenant_id");
```

An ordinary selected entity may contain native EF scalar/nested/optional complex values in
ordinary columns alongside JSON complex values/collections on its own table. Complex-only
changes use the existing save validator, ownership concurrency predicate and database policy.
Shared/inherited/split entity mappings and owned entities remain rejected. The
[base relational contract](../Gloaming.Persistence.EntityFrameworkCore/README.md#native-relational-complex-value-setup)
and [JSON contract](../Gloaming.Persistence.EntityFrameworkCore/README.md#native-json-value-setup-and-compatibility)
describe verified shapes and consumer migration obligations. The
[restricted relational proof](../tests/Postgres.Tests/RelationalRowSecurityTests.cs) exercises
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
interfaces. It also installs the existing shared save coordinator, so a separate
`ConfigureGloamingCapabilities` call is unnecessary here. Registration and installation are
idempotent. Its optional `scope` defaults to `RlsScope.Transaction`; see
[connection scope](#opt-in-connection-scope) for `RlsScope.TransactionOrConnection`. Every
context of one type within an operation scope uses the same value. There is no general
native-interceptor registry or connection-lease state machine.

## Policy-only tables

Some tables in a selected context are scoped only by their deployed policy, without EF tenant
ownership: Gloaming audit history, agent history and checkpoints, and conversation entries.
Those packages configure the entity and don't depend on this package; the consumer selects the
policy column on the builder they return:

```csharp
modelBuilder.ConfigureAudit("workspace", "history")
    .WithRlsPolicy(nameof(AuditRecord.TenantKey), settingName: "consumer.tenant_id");
modelBuilder.ConfigureAgentHistory("workspace")
    .WithRlsPolicy(nameof(AgentHistorySnapshot.PartitionKey), "consumer.tenant_id");
```

`WithRlsPolicy(propertyName, settingName)` works on any `EntityTypeBuilder`. The property is an
unconverted `string` on `text` or `character varying`, or a `Guid` on `uuid`, and may be
nullable. It adds no EF filter or save validation. The table uses the context's one setting and,
like `WithRls`, selects the context for runtime setup, so a context whose only selected tables
are policy-only also fails closed on reads without a transaction unless it opts in to
[connection scope](#opt-in-connection-scope). Deploy its policy like any
other, with the column type the property maps to.

Under the policy, rows whose column is NULL are invisible, and inserting NULL is rejected:
existing audit rows with a NULL `tenant_key` disappear when the policy is deployed. Gloaming
treats agent and conversation `PartitionKey` as opaque and can't check it, so the consumer must
write exactly the canonical tenant value the setting carries, such as `Guid.ToString("D")` when
the context also has `uuid` ownership. Rows under any other value are hidden.

## Existing operation owner begins the transaction

```csharp
await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
// Tenant context is already established in PostgreSQL when BeginTransactionAsync returns.
var notes = await database.Notes.ToArrayAsync(cancellationToken);
await database.SaveChangesAsync(cancellationToken);
await transaction.CommitAsync(cancellationToken);
```

No explicit `EstablishTenantDatabaseContextAsync` call, additional DI scope or RLS-specific
scope is needed per query/transaction. Existing HTTP middleware admits and initializes tenancy
once per request; worker hosts do so once per operation. The existing request/operation owner
still begins and ends the native transaction. This package adds no request transaction owner.

The interceptor's `TransactionStarted`/async callback receives the native transaction before EF
publishes `CurrentTransaction`. It executes a separate parameterized
`set_config(setting, tenant, true)` using that exact native transaction. The setup refuses a
nonempty authorizing baseline and verifies the returned tenant. If setup fails/cancels, it
disposes the unpublished native transaction, rolling it back before the failed attempt returns.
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
record, there is no in-memory readiness flag or tenant rebinding.

The [explicit utility](../../Gloaming.Tenancy/Gloaming.Tenancy.EntityFrameworkCore.Postgres/README.md)
remains independently usable for manually integrated consumers. The interceptor performs the
same local-setting primitive with EF's callback transaction; the DbContext extension cannot
be called unchanged in that callback because `CurrentTransaction` is not assigned yet.

## Opt-in connection scope

A context whose reads run outside a transaction can opt in per context type:

```csharp
services.AddDbContext<NotesContext>((provider, options) =>
    options.UseNpgsql(runtimeConnection)
        .UseRls<NotesContext>(provider, RlsScope.TransactionOrConnection));

// No transaction: EF opens the connection, the tenant is set for that open lifetime.
var notes = await database.Notes.ToArrayAsync(cancellationToken);
```

When EF opens the context's connection itself (`ConnectionOpened`/async), the interceptor runs
a separate parameterized `set_config(setting, tenant, false)`. As in transaction setup, it
refuses a nonempty baseline and verifies the returned tenant. Only then does it record that
this open connection belongs to the operation tenant. The record ends when the connection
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
- Adopted and ambient transactions, `Multiplexing` and `NoResetOnClose` stay rejected; an
  ambient transaction or an unsafe pool mode fails at the open.

Pool isolation relies on Npgsql's reset-on-close. When a pooled connection closes, Npgsql queues
`DISCARD ALL`, or its prepared-statement-preserving reset when automatic preparation is on, and
sends it before the next lease's first statement. Together with the empty-baseline refusal, a
reused physical connection either starts clean or fails setup; it never inherits another
tenant. The session value does remain on the idle backend until the next lease. The interceptor
sends no `RESET` on close, and Gloaming makes no promise to discard a physical connection whose
reset fails. The [connection-scope proofs](../tests/Postgres.Tests/ConnectionScopeTests.cs)
interleave tenants, tenantless and unselected contexts on one pooled backend and assert
`pg_backend_pid` reuse and the setting after each close, including after cancelled commands and
cancelled setup.

## Versioned policies protect reads and writes

Add explicit reviewed migration operations using the actual mapped table/column and setting:

```csharp
// Up
migrationBuilder.EnableTenantRowSecurity(
    table: "notes", tenantColumn: "partition",
    settingName: "consumer.partition_key", schema: "workspace");
// Down
migrationBuilder.DisableTenantRowSecurity(table: "notes", schema: "workspace");
```

These quote identifiers and emit ENABLE/FORCE plus a `FOR ALL` policy with both clauses:

```sql
USING ("partition" COLLATE "C" = NULLIF(current_setting('consumer.partition_key', true), ''))
WITH CHECK ("partition" COLLATE "C" = NULLIF(current_setting('consumer.partition_key', true), ''))
```

USING restricts eligible stored rows for reads/updates/deletes; WITH CHECK rejects foreign
inserts and ownership changes. Exact `C` comparison preserves opaque tenant distinctions even
on case-insensitive columns. These policies apply to bulk/raw SQL and native commands using
the same transaction, including when EF filters are disabled. Ownership stays consumer-populated.

For a `uuid` ownership column, pass `TenantColumnType.Uuid`; the helper cannot infer the type
from the model and defaults to `TenantColumnType.Text`:

```csharp
migrationBuilder.EnableTenantRowSecurity(
    table: "ledger", tenantColumn: "tenant_id",
    settingName: "consumer.tenant_id", schema: "workspace",
    columnType: TenantColumnType.Uuid);
```

Both clauses then cast the setting, not the column, so the column's index stays usable, and
omit `COLLATE`, which PostgreSQL rejects on `uuid`:

```sql
USING ("tenant_id" = NULLIF(current_setting('consumer.tenant_id', true), '')::uuid)
```

A missing or empty setting denies every row and rejects writes. A tenant that is not a `Guid`
fails the cast on the first protected statement, which aborts the transaction.
`DisableTenantRowSecurity` reverses either shape.

One setting may protect both `uuid`-owned tables and `text`-policy tables, such as an audit
`tenant_key`. The `uuid` policy matches any spelling of the same `Guid`; the `text` policy
matches only the exact string, so rows under another spelling are hidden, not leaked. Admit one
spelling per tenant, for example `Guid.ToString("D")`, and write exactly that value to
text-policy columns. The ownership save validator takes one key type per context
(`AddTenantOwnershipValidation<TContext, Guid>`); text-policy tables declared with
`WithRlsPolicy` rely on their deployed policies, not `HasTenantOwnership`.

`WithRls` and `WithRlsPolicy` select runtime setup; they do not scaffold/deploy policies.
Migrations enable table RLS permanently; the interceptor supplies the current transaction's or
connection's tenant, without runtime DDL. Automatic model-diff/snapshot scaffolding and
EnsureCreated policy creation remain deferred. The Down helper disables table RLS and drops
the [lane's exempt policy](#tenantless-lanes) if present, so review any additional policies
before using it.

## Verify the deployment

After migrations are applied, at deployment or startup, run the verifier with the restricted
runtime login. The context supplies only the model; build it however the host does:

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
and collation. It applies the same predicate as the migration helper and rolls back all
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
accounts.HasTenantOwnership(row => row.TenantId, () => RequiredTenant, "TenantScope")
    .WithRls("consumer.tenant_id", exemptRoles: ["accounts_lane"]);
```

`WithRlsPolicy` takes the same optional `exemptRoles`. Exempt roles are unquoted lowercase
PostgreSQL role names, each listed once; `public`, `none` and `pg_` roles are refused, because
PostgreSQL treats even a quoted `"public"` in a policy's role list as `PUBLIC`. **Deploy the
exempt policy** with the same roles:

```csharp
migrationBuilder.EnableTenantRowSecurity(
    table: "accounts", tenantColumn: "tenant_id", settingName: "consumer.tenant_id",
    schema: "workspace", columnType: TenantColumnType.Uuid,
    exemptRoles: ["accounts_lane"]);
```

Besides `gloaming_tenant`, the helper creates a second permissive policy:

```sql
CREATE POLICY gloaming_tenant_exempt ON "workspace"."accounts" FOR ALL TO "accounts_lane"
    USING (true) WITH CHECK (true);
```

PostgreSQL combines permissive policies with OR, so a session that holds the exempt role's
privileges reads and writes every row, and every other session still gets only
`gloaming_tenant`. The roles must exist when the migration runs. `DisableTenantRowSecurity`
drops the exempt policy too, if present. The `gloaming_tenant` and `gloaming_tenant_exempt`
policy names are reserved for the library.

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

services.AddPostgresRowSecurityLane<AccountsLane>();
services.AddDbContext<AccountsLane>((provider, options) =>
    options.UseNpgsql(laneConnection).UseRlsLane<AccountsLane>(provider, "accounts_lane"));
```

The consumer binds `laneConnection`; Gloaming takes no connection name and owns no connection
string. Every lane operation establishes `TenantContext.Tenantless()`:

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
- `UseRls` on the same context type, in either installation order;
- a different exempt role for the same context type within one operation scope.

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
privileged memberships, schema CREATE or policy-altering rights. Run the
[verifier](#verify-the-deployment) with that login after every migration; runtime setup alone
does not certify deployed policies/roles. Audit the tables the model doesn't select yourself.
Missing/empty settings deny rows and reject inserts under the matching policies.
Permission/grant checks within a tenant remain consumer-owned.

Use scoped, unpooled DbContext options and ordinary reset-enabled, non-multiplexed Npgsql.
An already-open connection is supported when this context begins the transaction. Adopted
transactions and ambient transactions are rejected; DbContext pooling, singleton/cross-operation
options, other transaction interceptors replacing/altering setup, and provider failover/execution-
strategy recovery have no support guarantee. External transaction poolers need a separate real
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

[Independent consumer](../tests/Postgres.Tests/ConsumerDatabase.cs),
[mixed uuid/text consumer](../tests/Postgres.Tests/LedgerDatabase.cs),
[audit history consumer](../tests/Postgres.Tests/AuditHistoryDatabase.cs),
[lane consumer](../tests/Postgres.Tests/LaneDatabase.cs),
[policy/role provisioning](../tests/Postgres.Tests/ProofDatabase.cs) and PostgreSQL proofs for
[text](../tests/Postgres.Tests/RowSecurityTests.cs) and
[uuid](../tests/Postgres.Tests/UuidRowSecurityTests.cs) ownership,
[connection scope](../tests/Postgres.Tests/ConnectionScopeTests.cs),
[lanes](../tests/Postgres.Tests/LaneTests.cs) and the
[verifier](../tests/Postgres.Tests/InventoryTests.cs) exercise this without
Wholesale, Access or HTTP dependencies. Run from the repository root:

```bash
dotnet test --project src/Gloaming.Persistence/tests/Postgres.Tests/Postgres.Tests.csproj
```

Use the [development guide](../../../docs/development.md) for containers.
[Optional Sales HTTP composition](../../../samples/Wholesale/Api/README.md#optional-sales-http-row-security)
adopts this capability for its finite table set with restricted credentials.
The [CQRS isolation fixture](../../../samples/Wholesale/IntegrationTests/Scenarios/Cqrs/TenantIsolation/README.md)
owns separate explicit setup. Neither example installs RLS by default in every application host.
