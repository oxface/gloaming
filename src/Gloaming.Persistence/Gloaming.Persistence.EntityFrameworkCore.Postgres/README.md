# Gloaming.Persistence.EntityFrameworkCore.Postgres

Optional transaction-local PostgreSQL RLS context for tenant-owned tables. It reads the
already established Gloaming Tenancy scope. Core Tenancy and ownership remain independent
of this package, PostgreSQL and consumer Access/FGA policy.

[ADR 0041](../../../docs/adr/0041-postgres-tenant-row-security-scope.md) records this
transaction-local contract and the extensions accepted for v0.4.0. uuid ownership (G1),
policy-only tables and the deployed-policy verifier (G2a) are implemented and described below.
The other extensions, opt-in connection-scoped reads, same-tenant adoption, policy scaffolding
and exempt-role lanes, are not yet; until they ship, this README describes the current
behavior, including the statements below that the ADR reverses.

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

`UseRls` installs one scoped interceptor implementing EF's transaction and command interfaces.
It also installs the existing shared save coordinator, so a separate
`ConfigureGloamingCapabilities` call is unnecessary here. Registration and installation are
idempotent. There is no general native-interceptor registry or connection-lease state machine.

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
are policy-only also fails closed on reads without a transaction. Deploy its policy like any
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

**All EF commands on a selected context require a transaction**, including reads, bulk/raw SQL
and queries of its global tables. Reads without a transaction fail instead of silently returning
no rows. Unselected models require neither tenancy nor a transaction. If a protected request
currently has no transaction, its existing operation owner must begin one once around the work.

Commit/full rollback ends local context immediately, even on an open connection. Each new
transaction establishes it again. Ordinary savepoints are created after setup, so rolling back
to them retains the tenant. Retry the whole failed attempt from fresh database state; do not
change tenancy or the setting behind EF. There is no in-memory readiness flag or tenant rebinding.

The [explicit utility](../../Gloaming.Tenancy/Gloaming.Tenancy.EntityFrameworkCore.Postgres/README.md)
remains independently usable for manually integrated consumers. The interceptor performs the
same local-setting primitive with EF's callback transaction; the DbContext extension cannot
be called unchanged in that callback because `CurrentTransaction` is not assigned yet.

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
Migrations enable table RLS permanently; the interceptor supplies the current transaction's
tenant, without runtime DDL. Automatic model-diff/snapshot scaffolding and EnsureCreated policy
creation remain deferred. The Down helper disables table RLS, so review any additional policies
before using it.

## Verify the deployment

After migrations are applied, at deployment or startup, run the read-only verifier with the
restricted runtime login. The context supplies only the model; build it however the host does:

```csharp
IReadOnlyList<TenantRowSecurityTable> verified =
    await TenantRowSecurityInventory.VerifyAsync(notesContext, runtimeConnection, cancellationToken);
```

For every table selected with `WithRls` or `WithRlsPolicy`, it checks that the table and policy
column exist, the column has the expected PostgreSQL type, RLS is enabled and forced, and
exactly one `gloaming_tenant` policy is permissive `FOR ALL TO PUBLIC` with USING and WITH CHECK
matching the model's column, setting and policy shape. Expressions from `pg_get_expr` are
compared by tokens, allowing the grouping parentheses, `::text` casts and identifier quoting
PostgreSQL adds when it deparses. The verifier deparses with only `pg_catalog` on the search path
so non-built-in functions, operators and collations stay qualified and don't match. It also
checks the policy's catalog dependencies for unexpected operators, including operators the
rendered expression doesn't show. Other permissive policies fail verification; restrictive
policies are returned in `RestrictivePolicies`.
Unqualified tables resolve in the runtime connection's original search path. Use the same
database, login and search path that the application uses.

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
A failure throws one `InvalidOperationException` naming the affected table or role and the rule
it violated. A context that selects no tables is refused.

The verifier certifies only the tables the model selects. Classifying every table in the
database as selected or deliberately global stays a consumer model test, as do grants, other
credentials and functions or views over protected tables.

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
proxy proof; transaction-local lifetime alone is not a tested deployment guarantee.

Direct ADO.NET commands are not intercepted: use the initialized native transaction and do not
alter its setting or lifetime behind EF. A credential holder can forge the mutable custom GUC.
This is tenant isolation, not tenant authentication, membership admission, within-tenant
permissions, ownership stamping, tenant transfer or relationship enforcement. Global/transport
work needs a separately authorized context/lane.

Both capability registration and `UseRls` installation are required. Missing registration fails
at options installation; a selected save detects missing `UseRls`. Omitting all interception can
bypass application checks, so it is unsupported setup rather than a certified failure mode.

## Consumer and proofs

[Independent consumer](../tests/Postgres.Tests/ConsumerDatabase.cs),
[mixed uuid/text consumer](../tests/Postgres.Tests/LedgerDatabase.cs),
[audit history consumer](../tests/Postgres.Tests/AuditHistoryDatabase.cs),
[policy/role provisioning](../tests/Postgres.Tests/ProofDatabase.cs) and PostgreSQL proofs for
[text](../tests/Postgres.Tests/RowSecurityTests.cs) and
[uuid](../tests/Postgres.Tests/UuidRowSecurityTests.cs) ownership and the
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
