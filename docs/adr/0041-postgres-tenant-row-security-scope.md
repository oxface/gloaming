# 0041: PostgreSQL tenant row security scope

Date: 2026-12-09. Status: Implemented.

## Context

`Gloaming.Persistence.EntityFrameworkCore.Postgres` supplies optional tenant row-level security
(RLS) for consumer-owned tables. A consumer adopting RLS across several tenant-owned module
contexts needs `uuid` ownership, reads outside a transaction, atomic writes across contexts,
policies on tables that other Gloaming packages configure, policies derived from the model and
deliberate tenantless work. This record sets out the transaction-local baseline and the
extensions that amend it. The
[package contract](../../src/Gloaming.Persistence/Gloaming.Persistence.EntityFrameworkCore.Postgres/README.md)
describes the supported setup and limits.

## Transaction-local baseline

- `HasTenantOwnership(...).WithRls(settingName)` selects a context for setup. One context uses
  one qualified lowercase setting name.
- `UseRls<TContext>(provider)` installs one scoped interceptor. On `TransactionStarted`, it runs
  `pg_catalog.set_config(setting, tenant, true)` on the native transaction before EF publishes
  it. Setup refuses a non-empty baseline and verifies the returned value. If setup fails, it
  disposes the native transaction. Setup and the adoption check call `pg_catalog` functions by
  schema-qualified name and compare with `OPERATOR(pg_catalog.=)`, and the check compares
  under `pg_catalog."C"`, so same-named functions, operators or collations earlier on the search
  path can't replace them.
- By default, reader, non-query and scalar commands on a selected context require that
  context's own initialized transaction and `RequireTenant()`.
  [Connection scope](#opt-in-connection-scoped-reads) permits commands outside a transaction on
  an initialized connection. Saves still require a caller transaction.
- Commit or full rollback ends the setting. Savepoints are created after setup and keep it.
- By default the package rejects adopted transactions (`TransactionUsed`);
  [same-tenant adoption](#same-setting-same-tenant-adoption) adds an opt-in.
  It also rejects ambient transactions, `Multiplexing` and `NoResetOnClose`.
- Policies are explicit migration operations. They enable and force RLS and create one
  `gloaming_tenant` `FOR ALL TO PUBLIC` policy:
  `"col" COLLATE "C" = NULLIF(current_setting('<setting>', true), '')`. A missing or empty
  setting denies rows and rejects writes.
- RLS provides tenant isolation, not authentication. A credential holder can forge the custom
  setting. Membership, within-tenant permissions and ownership stamping stay consumer-owned.

Transaction-local setup remains the default for every option below.

## Decision

### `Guid` ownership on `uuid` columns

`WithRls` also accepts unconverted, non-nullable `Guid` ownership mapped to PostgreSQL `uuid`.
The concurrency-token and `ValueGenerated.Never` rules are unchanged. Nullable `Guid`,
`Guid`↔`string` converters and `Guid` on non-uuid columns stay rejected.

The migration helpers gain `TenantColumnType columnType = TenantColumnType.Text`. A helper can't
infer the column type from the model. `Uuid` emits:

```sql
"col" = NULLIF(current_setting('<setting>', true), '')::uuid
```

There's no `COLLATE` clause, because PostgreSQL rejects collation on uuid.

Transaction setup accepts any spelling of a `Guid` as the tenant and writes it unchanged; the
library adds no runtime tenant-format rule. Isolation already fails closed without one. A tenant
that isn't a `Guid` makes the `::uuid` cast fail on the first protected statement, which aborts
the transaction. Another spelling of the same `Guid`, such as uppercase or braced, is the same
tenant for uuid tables. Text tables under the same setting, such as audit `tenant_key`, compare
it exactly under `COLLATE "C"`, so they hide rows written under a different spelling rather
than leaking them. Consistent spelling is therefore a consumer obligation, not library policy.
A context may mix uuid-owned tables and text policy-only tables under its one setting. Its
`HasTenantOwnership` declarations share one key type, because the ownership save validator
resolves one tenant key type per context.

Other key types, such as `integer` or `bigint`, are additive later when a consumer needs them:
an enum member, a predicate and PostgreSQL proofs. They aren't part of this decision.

Rejected alternatives:

- Casting the column (`"col"::text = setting`): the policy can't use the uuid index.
- Requiring a text ownership column: this contradicts EF's native `Guid` mapping.
- Requiring the canonical "D" `Guid` at transaction setup: it adds a runtime rule but no
  isolation, because malformed tenants already fail and other spellings only hide text rows.

### Opt-in connection-scoped reads

`UseRls<TContext>(provider, scope: RlsScope.TransactionOrConnection)` opts in. The default,
`RlsScope.Transaction`, keeps the baseline behavior.

- When EF opens a connection itself outside a transaction (`ConnectionOpened`/`Async`), the
  interceptor sets the tenant with `pg_catalog.set_config(setting, tenant, false)` and verifies
  it. As in transaction setup, it refuses a non-empty baseline. Only after verification does it
  record that this open connection lifetime belongs to that tenant.
- Connection mode applies only to connections EF opened. A connection the caller supplied
  already open produces no open callback, and its lifetime is unknown, so it stays
  transaction-only.
- `TransactionStarted` still sets the transaction-local value. It accepts a non-empty baseline
  only when this interceptor initialized the connection for the same tenant. Any other baseline
  is still refused.
- The command guard accepts either a self-begun initialized transaction or a connection this
  interceptor initialized for the current tenant. `SaveChanges` still requires a caller
  transaction.
- The rejections of adopted transactions, ambient transactions, `Multiplexing` and
  `NoResetOnClose` stay. `TransactionUsed` is relaxed only by same-tenant adoption.

Pool isolation relies on Npgsql's reset-on-close. When a pooled connection closes, Npgsql queues
`DISCARD ALL`, or its prepared-statement-preserving equivalent, and sends it ahead of the first
statement of the next lease. Here, that first statement is the setup command. Together with the
empty-baseline refusal, a reused physical connection either starts clean or fails setup. It
never inherits a previous tenant. The session value does stay on the idle backend until reuse.
Gloaming sends no `RESET` in `ConnectionClosing`; it would only be defense in depth, not the
guarantee. No supported Npgsql API is known that discards a specific physical connection after a
failed reset, so Gloaming makes no physical-disconnect promise. Proofs assert `pg_backend_pid`
reuse and `current_setting` after reuse on both reset paths.

This adds one record per open connection lifetime. It is not a general connection-lease state
machine. Cost: one extra round trip per EF-opened connection. In autocommit, EF opens a
connection for each query, so that means one extra round trip per query.

Rejected alternatives:

- A `BeginOrJoinRlsTransactionAsync` helper that begins a transaction or joins the current one:
  with connection scope, reads don't need it, and its "commit only if owned" semantics
  duplicate EF's transaction ownership with a second ambiguous owner.
- Prefixing each command with `set_config`: the interceptor would rewrite SQL. The package
  rewrites no SQL or results.
- Session setup on caller-supplied open connections: the package can't observe the connection's
  lifetime or reset.
- `ConnectionClosing` `RESET` as the primary guarantee: it can fail or be cancelled without a
  supported way to discard the connection.

### Same-setting, same-tenant adoption

`UseRls<TContext>(provider, adoption: RlsAdoption.SameSettingAndTenant)` opts in. The default,
`RlsAdoption.Reject`, keeps the baseline behavior: `TransactionUsed` rejects every adopted
transaction.

Adoption is accepted only for an EF transaction whose whole lifetime Gloaming observes. The
owner is a participating context: a selected context in the same operation scope that began the
transaction through EF, with its own interceptor initializing and verifying the setting at
`TransactionStarted`. The owner's transaction must still be open. The scope records each such
transaction as one owner lifetime: the native transaction, EF's transaction id, the owner's EF
connection, the setting and the tenant. The lifetime ends when the owner commits or rolls back,
including a failed commit or rollback. Only the owner's commit or rollback ends it: the owner is
matched by its EF connection and transaction id, because `UseTransaction` lets a caller reuse
the owner's id, and EF reports another context's rejected commit or rollback as failed too. It
also ends when the owner's EF connection no longer holds that transaction, which covers dispose
and owner-context disposal, and when a selected owner begins a new transaction on the same
native object.

With the opt-in, `TransactionUsed`/`Async` accepts a transaction only when it is an open owner
lifetime for the adopting context's setting name and the operation tenant. It then reads
`pg_catalog.current_setting(setting, true)` on the transaction, which must still equal the
tenant. That read rejects a value cleared or changed after setup; it reads the effective value
only, so it can't tell a session value from a transaction-local one. The lifetime check carries
the provenance. Rejected: an empty value, another tenant, another setting name, a transaction
begun by an unselected context or by the caller without EF, a transaction an owner began in
another operation scope, an owner transaction that has ended, and ambient transactions. A
transaction begun outside a participating owner on a connection that connection scope
initialized for the same tenant is rejected too: it carries the tenant, but Gloaming did not see
it begin.

The adopting context is bound to that one lifetime, and only the owner ends it. The adopting
context's commit and rollback are rejected: ending the native transaction behind the owner
would leave the owner's EF transaction pointing at a native object that a later transaction can
reuse. For the same reason, while the lifetime is open, every other context carrying the
interceptor is refused commit and rollback of its native transaction before any SQL, leaving
the lifetime open. This covers a `UseRls` context without a setting: it performs no setup and
no adoption check, so EF lets it adopt any transaction. It also covers a context built with
another operation scope's provider, which can't see the owner's scope: each lifetime's owner is
also recorded process-wide, keyed weakly by native transaction and holding the owner's EF
connection weakly, and the end check consults that record. Its own transactions are unaffected.
Disposing an adopted EF transaction doesn't end the native transaction, because EF doesn't own
it. The adopting context's command guard, save check and savepoint operations require the
lifetime to still be open on the same native object. Npgsql reuses one native transaction
object per physical connection, so once the owner's transaction ends, an adopter still holding
the object is rejected before business SQL, even when the object now carries a new transaction.
Savepoint rollback in the adopting context keeps the tenant. A rejected, failed or cancelled
adoption check records nothing and leaves the transaction to its owner, which ends and disposes
it.

This is per-owner lifetime state, one record per open owner transaction in the operation scope,
plus the process-wide owner record that only the end check reads; adoption stays bound to the
operation scope. It is not lifecycle state shared across participants: there is no join count,
commit coordination or participant registry, and the owner's own command guard is unchanged.
Gloaming observes lifetimes through EF. Committing, rolling back or disposing the native
transaction directly, with transaction-control SQL, or through a context built without `UseRls`
bypasses that observation and is unsupported; it already leaves the owner's own EF transaction
stale.

There's no separate adoption API. The adopting context is built on the shared connection with
`UseNpgsql(connection).UseRls<TContext>(provider, adoption: ...)`, using the operation's scoped
provider. Building options by hand without `UseRls` is unsupported. The adopting context
receives the shared connection already open, so it gets no open callback for that open
lifetime, and connection mode doesn't initialize it for the adopting context; adoption relies on
the owner's transaction. If EF later reopens the connection for the adopting context after the
owner closed it, that is an ordinary EF open, with or without connection mode.

Rejected alternatives:

- Accepting any native transaction whose effective setting equals the tenant. A retained native
  object doesn't prove it still refers to the verified lifetime, because Npgsql reuses it for
  later transactions, and the check would accept transactions whose beginning Gloaming never
  saw.
- A second transaction-local marker setting: the marker can be forged like the tenant setting,
  and it doesn't bind the adopter to one lifetime either.
- Lifecycle state shared across participants, such as join counts or coordinated commit: the
  owner already decides the outcome, and binding each adopter to the owner's lifetime is
  enough to reject stale use.

### Policy-only tables and a deployed-policy verifier

`entity.WithRlsPolicy(propertyName, settingName)` works on any `EntityTypeBuilder`. A consumer
applies it to entities that other Gloaming packages configure: audit history, agent checkpoints,
agent history and conversation entries. Those packages gain no dependency on the RLS package.
The declaration doesn't require `HasTenantOwnership`. The column may be `text`, `varchar` or
`uuid`, and may be nullable. Rows with NULL are invisible, and inserting NULL is rejected.

A policy-only table participates in the one-setting rule. It also selects the context for
runtime setup, like `WithRls`, so a context that has only policy-only tables fails closed on
reads without setup instead of returning no rows.

`TenantRowSecurityInventory.VerifyAsync<TContext>(context, runtimeConnection, cancellationToken)`
checks the deployment with the restricted runtime login. In a read-only transaction, for every
table selected or declared policy-only it checks:

- that it is an ordinary table outside any partition or inheritance tree. A query that names
  a partition, or an inheritance parent or child, applies only that relation's own policies,
  so partitioned and inheritance tables are unsupported rather than checked relation by
  relation;
- `relrowsecurity` and `relforcerowsecurity`;
- exactly the expected `gloaming_tenant` policy for the column, setting and type;
- no other permissive policy except a [lane's](#tenantless-lanes-with-exempt-role-policies)
  exempt policy. Restrictive policies only narrow access, so it reports them without failing.

PostgreSQL deparses the deployed clauses and the migration helper's expected predicate with
`pg_get_expr` under `SET LOCAL search_path = pg_catalog`. It renders the expected predicate by
creating policies on temporary tables with the deployed columns' exact names, types and
collations. That probe runs in one separate read-write transaction on the same connection and
is always rolled back: PostgreSQL refuses `CREATE` in the read-only catalog transaction even
for temporary tables. Verification therefore requires a writable endpoint, not a
[hot standby](https://www.postgresql.org/docs/18/hot-standby.html). Both deployed clauses must
match the server's rendering exactly. The verifier also checks operator dependencies because the
deparser does not show which equality operator backs `NULLIF`. The runtime login needs
`TEMPORARY` on the connected database; without it the verifier throws an
`InvalidOperationException` naming the missing privilege and the database. Custom column
collations also require `USAGE` on the collation's schema for qualified lookup; the probe needs
no permanent-schema `CREATE` grant. PostgreSQL errors from executing the probe, including a
schema `USAGE` denial, propagate as `PostgresException` rather than table or role violations.

The verifier checks that the runtime login:

- connects as itself and sees an empty setting baseline;
- has none of `SUPERUSER`, `BYPASSRLS`, `CREATEROLE` or `REPLICATION`, and no membership in
  `pg_execute_server_program`, `pg_read_server_files` or `pg_write_server_files`;
- does not own the connected database, a selected table or that table's schema, and has no
  `CREATE` on selected tables' schemas;
- holds no `TRUNCATE`, `REFERENCES` or `TRIGGER` on a selected table. Row security doesn't
  limit `TRUNCATE`, creating triggers or foreign-key checks, so these privileges would reach
  other tenants' rows even under a correct policy.

Attribute, predefined-role, ownership and privilege checks include direct and transitive
membership, regardless of `INHERIT` and `SET`; privileges granted to `PUBLIC` count too. The
same rule applies on every version: `SUPERUSER` and
`BYPASSRLS` bypass RLS directly, physical replication operates outside row policies, and
PostgreSQL reserves server file and program roles for trusted administrators. `CREATEROLE` had
broader authority before [PostgreSQL 16](https://www.postgresql.org/docs/16/release-16.html); the
runtime login needs no role administration on any version. The database owner is the implicit member
of [`pg_database_owner`](https://www.postgresql.org/docs/18/predefined-roles.html). Database
ownership is not a blanket RLS bypass, but its administrative rights are incompatible with the
restricted runtime login even when selected tables have a different owner. A schema owner can
[drop any table](https://www.postgresql.org/docs/18/sql-droptable.html) in its schema and grant
itself `CREATE` again, so schema ownership fails whatever `CREATE` the login holds.

Every table or role violation names the object and the rule. The verifier certifies only
declared tables. Classifying every table as selected or deliberately global stays a consumer
model test, as does auditing the data grants (`SELECT`, `INSERT`, `UPDATE`, `DELETE`), which
row security governs.

Rejected alternative: hard-coding one reference expression per column type. That avoids
`TEMPORARY` but ties verification to one version's deparser output.

### Model-derived policy scaffolding

The opt-in `UseTenantRowSecurityMigrations()` scaffolds policies from the model. Selection
stores one Gloaming table annotation carrying the column, setting, column type and the lane's
exempt roles. An `NpgsqlAnnotationProvider` override exposes it on the relational table. EF's
own model differ then emits `CreateTable`, `AlterTable` and `DropTable` operations carrying the
old and new annotation, and the snapshot records it. An `NpgsqlMigrationsSqlGenerator` override
turns those operations into policy SQL. This is the mechanism Npgsql uses for its own table
features.

- Adding a table, or adding the annotation, emits ENABLE, FORCE and the policies. This also
  works in a squashed initial migration.
- Changing the column, type, setting or exempt roles drops and recreates the policies.
- Removing the annotation drops the policies, NO FORCE, then DISABLE. Dropping a table needs no
  extra SQL.
- PostgreSQL refuses `ALTER COLUMN TYPE` on a column a policy uses, so the generator drops the
  policies, alters the column, and recreates them.
- `HasPendingModelChanges()` is false after migrations are applied.

The `gloaming_tenant` and `gloaming_tenant_exempt` policy names are reserved for the library.
Scaffolded SQL replaces them in place, so tables whose policies came from the explicit helpers
can adopt scaffolding. The explicit helpers remain for hand-written migrations. `EnsureCreated`
policy creation stays unsupported unless proven.

The SQL is generated when a migration is applied, not when it is scaffolded. A design-time or
migration-applying host that omits `UseTenantRowSecurityMigrations()` applies the table changes
silently, without policies. The verifier is the deployment gate for that failure.

Rejected alternatives:

- Replacing EF's internal `IMigrationsModelDiffer`: it is internal and would couple the package
  to EF's diff implementation.
- Generating explicit helper calls into migration files through a design-time code generator:
  migrations would no longer need the override, but snapshot diffing would still need the
  annotation, so the design-time surface doubles.

### Tenantless lanes with exempt-role policies

A lane is a distinct DbContext type for deliberate
[tenantless execution](../../CONTEXT.md). It uses a separate login that belongs to an exempt
role.

- `exemptRoles` on `WithRls`, `WithRlsPolicy` and the migration helpers adds one more permissive
  policy, `gloaming_tenant_exempt ... FOR ALL TO <roles> USING (true) WITH CHECK (true)`. The
  verifier reports every exempt role per table and fails when the ordinary runtime login is a
  role the model declares exempt or a member (`pg_has_role(..., 'MEMBER')`) of one. A login
  that isn't a member can't `SET ROLE` to it.
- `AddPostgresRowSecurityLane<TLane>()` and `UseRlsLane<TLane>(provider, exemptRole)` install a
  lane interceptor. It sets no tenant setting. On each connection EF opens, and on each
  transaction the lane begins, it asserts that `current_user` holds the role's privileges
  (`pg_has_role(current_user, role, 'USAGE')`, which is how PostgreSQL applies `TO <role>`
  policies) and is neither a superuser nor `BYPASSRLS`. Commands on a connection the lane hasn't
  verified are rejected. A misconfigured login therefore fails, instead of silently reading
  nothing or writing nothing under the tenant policy.
- The lane requires an established `TenantContext.Tenantless()`. A selected tenant or an
  uninitialized context is rejected, so a tenant request scope can't use a lane by accident.
- The consumer binds connections. Gloaming doesn't take a connection name or own connection
  strings.

**Tenantless execution, ownership filters and save validation.** A lane model must not declare
tenant ownership or tenant selection. `UseRlsLane` rejects a model with any
`HasTenantOwnership` declaration (found with the public `FindTenantOwnershipProperty`) or any
`WithRls`/`WithRlsPolicy` selection. One context type can't install both `UseRls` and
`UseRlsLane`. The lane therefore maps the same tables without ownership filters or
ownership-validated saves, and the exempt policy is its only database authority. The lane maps
those tables with `ExcludeFromMigrations()`, so the tenant context's migrations remain the only
schema owner. Tenant contexts are unchanged. Their filters and validators still call
`RequireTenant()` and fail on a tenantless context.

**No core Persistence or Tenancy change is required.** The exclusivity check uses an existing
public API, and `TenantContext.Tenantless()` already exists.

**Role names, lane state, verification and scaffolding:**

- Exempt roles are unquoted lowercase role names, each listed once. `public`, `none` and `pg_`
  names are refused everywhere a role is accepted: PostgreSQL reads even a quoted `"public"` in
  a policy's role list as `PUBLIC`, which would exempt every session.
- The lane keeps one record per verified open connection, like connection scope's session
  record, and drops it when the connection leaves the Open state. A caller-supplied open
  connection is verified only when the lane begins a transaction on it.
- The verifier renders the expected exempt clauses on the same temporary probe tables as
  `gloaming_tenant`, with no hard-coded expression. `DisableTenantRowSecurity` also drops the
  exempt policy if it exists, so it reverses either form of `EnableTenantRowSecurity`.
- An ownership filter on a lane model throws `TenantRequiredException` before the lane sees a
  connection. That is still fail-closed; the lane's own model check covers unfiltered paths.
- The scaffolding annotation's `exemptRoles` array is optional, in ordinal order and written
  only when the selection declares roles, so annotations of tables without roles are
  unchanged. The strict parser accepts it as the only optional property and applies the
  declaration's role rules. Every scaffolded drop also runs
  `DROP POLICY IF EXISTS gloaming_tenant_exempt`, so a role change, an adoption of
  helper-deployed policies and a deselection replace or remove both reserved policies.

Rejected alternatives:

- `BYPASSRLS`: it applies to every table in the database, including tables with policies
  Gloaming doesn't own, and per-table policies can't express or audit it.
- Tenantless-aware ownership filters in core, such as `context.IsTenantless || owner == tenant`,
  with validation skipped when tenantless: this couples every ordinary context to a fail-open
  runtime switch and contradicts the glossary rule that tenantless isn't unrestricted.
- One context type with a per-call `IgnoreQueryFilters` and unregistered validation: every query
  site would need the bypass, and the context type would no longer identify the lane.
- Connection-name binding in `AddPostgresRowSecurityLane`: this is consumer configuration.

## Consumer obligations

- Deploy policies, and provision the restricted runtime login, migration authority, exempt
  roles, the lane login and grants. Run `VerifyAsync` with the runtime login after migrations
  are applied, at deployment or startup.
- Forcing row security keeps an owning login under the policy if verification is skipped. It
  also covers the owner itself, so data migrations after the policies exist need a role that
  bypasses row security (superuser or `BYPASSRLS`), a migration role declared exempt, or the
  tenant setting per tenant. Run by the owner without one, `UPDATE` and `DELETE` affect no rows
  and still succeed, and an `INSERT` that writes a row fails.
- When a uuid table shares the setting, admit one spelling per tenant, for example
  `Guid.ToString("D")`, and write exactly that value to every text column under that setting,
  including Gloaming audit `tenant_key` and agent or conversation `PartitionKey`. Gloaming
  treats `PartitionKey` as opaque and can't check it. Rows under another spelling, and existing
  audit rows with NULL `tenant_key`, become invisible.
- Connection mode needs reset-enabled, non-multiplexed Npgsql. It is unsupported behind
  transaction-mode or statement-mode external poolers, which would leak session settings and
  which Gloaming can't detect. Budget the extra round trip per EF-opened connection.
- Build adopting contexts with `UseRls(..., adoption: ...)` on the shared connection, in the
  owner's operation scope. End the transaction only through the owner.
- With scaffolding, install `UseTenantRowSecurityMigrations()` in both design-time and
  migration-applying options. Avoid other `ReplaceService` registrations for the same EF
  services.
- Lane code is privileged maintenance. Lanes don't validate ownership, so lane code must set
  ownership explicitly and is the only place a tenant transfer can happen. Map lane tables
  without ownership, exclude them from migrations, and establish a tenantless context.

## Consequences

The package contract states connection scope, adoption, policy-only selection, scaffolding and
lanes as optional modes over the unchanged transaction-local default. The new runtime state is
the per-open-connection record of connection scope, the per-owner transaction lifetime record of
adoption and the lane's per-connection verification record. Tenancy and base Persistence keep
their interfaces. A consumer can adopt RLS without wrapping every read in a transaction, while
keeping atomic cross-module writes and model-derived policies. Deliberate cross-tenant work gets
a lane whose authority is visible in deployed policies and checked by the verifier.
