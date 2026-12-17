# 0041: PostgreSQL tenant row security scope

Date: 2026-12-09. Status: Implemented.

## Context

`Gloaming.Persistence.EntityFrameworkCore.Postgres` supplies optional tenant row-level security
(RLS) for consumer-owned tables. A consumer adopting RLS across several tenant-owned module
contexts needs `uuid` ownership, reads outside a transaction, atomic writes across contexts,
policies on tables that other Gloaming packages configure, policies derived from the model and
deliberate tenantless work. This record states the decisions, their reasons and the rejected
alternatives. The
[package contract](../../src/Gloaming.Persistence/Gloaming.Persistence.EntityFrameworkCore.Postgres/README.md)
owns the setup, mechanics, consumer obligations and limits; each decision links to the section
it governs.

## Decision

### Transaction-local default

The tenant setting is transaction-local by default. `HasRlsSetting` declares one setting per
context, and `WithRls` selects a table, and with it the context. One scoped interceptor, which
`UseRls` installs, sets the tenant on each transaction a selected context begins, before EF
publishes the transaction, and rejects commands on a selected context outside that transaction.
Every option below extends this default without changing it
([contract](../../src/Gloaming.Persistence/Gloaming.Persistence.EntityFrameworkCore.Postgres/README.md#existing-operation-owner-begins-the-transaction)).

- Commit or full rollback ends the setting, so it can't outlive the work it scopes. Reads
  without a transaction fail instead of silently returning no rows.
- Setup refuses a non-empty baseline, so a role or session default can't authorize work, and
  it calls `pg_catalog` functions and operators by qualified name, so same-named objects
  earlier on the search path can't replace them.
- The package rewrites no SQL or results and adds no transaction owner: the existing operation
  owner begins and ends the transaction.
- RLS provides tenant isolation, not authentication or authorization within a tenant.

### `Guid` ownership on `uuid` columns

`WithRls` also accepts unconverted, non-nullable `Guid` ownership mapped to PostgreSQL `uuid`.
The deployed policy follows the column type the model maps: for `uuid` it casts the setting,
not the column, and has no `COLLATE` clause, which PostgreSQL rejects on `uuid`. Other key
types, such as `integer` or `bigint`, are not part of this decision
([policy shape](../../src/Gloaming.Persistence/Gloaming.Persistence.EntityFrameworkCore.Postgres/README.md#deploy-policies-apply-then-verify)).

Transaction setup accepts any spelling of a `Guid` as the tenant and writes it unchanged; the
library adds no runtime tenant-format rule. Isolation already fails closed without one: a
tenant that isn't a `Guid` fails the cast on the first protected statement, and another
spelling of the same `Guid` only hides rows in text tables under the same setting. Consistent
spelling is therefore a consumer obligation, not library policy. A context's
`HasTenantOwnership` declarations share one key type because the ownership save validator
resolves one tenant key type per context.

Rejected alternatives:

- Casting the column (`"col"::text = setting`): the policy can't use the uuid index.
- Requiring a text ownership column: this contradicts EF's native `Guid` mapping.
- Requiring the canonical "D" `Guid` at transaction setup: it adds a runtime rule but no
  isolation, because malformed tenants already fail and other spellings only hide text rows.

### Opt-in connection-scoped reads

A context type opts in at registration with `RlsScope.TransactionOrConnection`;
`RlsScope.Transaction` stays the default. The interceptor then also sets the tenant for the
session of each connection EF opens and accepts commands outside a transaction on that open
connection. Saves still require a transaction. This adds one record per open connection
lifetime, not a general connection-lease state machine
([contract](../../src/Gloaming.Persistence/Gloaming.Persistence.EntityFrameworkCore.Postgres/README.md#opt-in-connection-scope)).

- The scope is a registration value rather than an argument to each `UseRls` call, so
  contexts of one type can't disagree about it within an operation scope.
- Only connections EF opens qualify, because the interceptor observes their whole open
  lifetime. A connection the caller supplied already open produces no open callback and has an
  unknown lifetime.
- Pool isolation rests on Npgsql's reset-on-close together with the empty-baseline refusal: a
  reused physical connection either starts clean or fails setup. A `RESET` on close would only
  be defense in depth, and no supported Npgsql API is known that discards a specific physical
  connection after a failed reset, so Gloaming makes no physical-disconnect promise.

Rejected alternatives:

- A `BeginOrJoinRlsTransactionAsync` helper that begins a transaction or joins the current one:
  with connection scope, reads don't need it, and its "commit only if owned" semantics
  duplicate EF's transaction ownership with a second ambiguous owner.
- Prefixing each command with `set_config`: the interceptor would rewrite SQL.
- Session setup on caller-supplied open connections: the package can't observe the connection's
  lifetime or reset.
- `ConnectionClosing` `RESET` as the primary guarantee: it can fail or be cancelled without a
  supported way to discard the connection.

### Same-setting, same-tenant adoption

Every selected context applies one adoption check to `UseTransaction`; there is no opt-in. It
accepts only a transaction whose whole lifetime Gloaming observes: one that a selected context
in the same operation scope began and initialized through EF, still open, for the same setting
and tenant, and whose effective setting still equals the tenant. The adopting context is bound
to that one owner lifetime, and only the owner ends the transaction. There is no separate
adoption API: the adopting context is built with `UseRls` and the operation's provider on the
shared connection
([contract](../../src/Gloaming.Persistence/Gloaming.Persistence.EntityFrameworkCore.Postgres/README.md#same-tenant-adoption)).

- An opt-in flag could only turn the check's success into a rejection, so it adds no isolation.
- The effective-setting read rejects a value cleared or changed after setup, but it can't tell
  a session value from a transaction-local one. The observed owner lifetime carries the
  provenance, so a transaction begun outside an owner on a connection-scope session is
  rejected even though it carries the tenant.
- Npgsql reuses one native transaction object per physical connection, so a retained native
  object doesn't prove it still refers to the verified lifetime. Binding the adopter to the
  owner lifetime rejects stale use even when the object carries a newer transaction.
- The adopting context's commit and rollback are refused: ending the native transaction behind
  the owner would leave the owner's EF transaction pointing at a native object that a later
  transaction can reuse. The owner is matched by its EF connection as well as the transaction
  id, because `UseTransaction` lets a caller reuse the owner's id.
- The state is per owner lifetime and per adopter binding within the operation scope; none of
  it is process-wide, and nothing is shared across participants. Ending the transaction outside
  the owner, on the native object, with transaction-control SQL or through a context that
  performs no check, bypasses EF's observation and is unsupported rather than refused.

Rejected alternatives:

- Accepting any native transaction whose effective setting equals the tenant: the check would
  accept reused native objects and transactions whose beginning Gloaming never saw.
- A second transaction-local marker setting: the marker can be forged like the tenant setting,
  and it doesn't bind the adopter to one lifetime either.
- An adoption opt-in passed to `UseRls`: it gates the same check, adds no isolation, and every
  context of one type in an operation scope would have to repeat the same value.
- Refusing every non-owner's commit and rollback through a process-wide owner record, keyed by
  native transaction: it closes only one of the routes to the same state (the native object,
  transaction-control SQL and contexts without `UseRls` stay open), and it would be the
  package's only process-wide record of consumer transactions. The binding that holds
  isolation is on the adopter side.
- Lifecycle state shared across participants, such as join counts or coordinated commit: the
  owner already decides the outcome, and binding each adopter to the owner's lifetime is
  enough to reject stale use.

### Policy-only tables and a deployed-policy verifier

`entity.WithRlsPolicy(propertyName)` selects a table that only its deployed policy scopes, on
any `EntityTypeBuilder`. A consumer applies it to entities that other Gloaming packages
configure, such as audit history, agent history and conversation entries, so those packages
gain no dependency on the RLS package. Like `WithRls`, it selects the context for runtime
setup, so a context with only policy-only tables fails closed on reads without setup instead
of returning no rows
([contract](../../src/Gloaming.Persistence/Gloaming.Persistence.EntityFrameworkCore.Postgres/README.md#policy-only-tables)).

`TenantRowSecurityInventory.VerifyAsync` certifies, with the restricted runtime login, the
deployed policies of every selected table and the login's roles and privileges
([contract](../../src/Gloaming.Persistence/Gloaming.Persistence.EntityFrameworkCore.Postgres/README.md#verify-the-deployment)).

- PostgreSQL renders the expected policy itself, on temporary probe tables with the deployed
  column's exact name, type and collation, and the verifier compares both clauses exactly. The
  comparison doesn't depend on one server version's deparser output. The cost is a writable
  endpoint and `TEMPORARY` for the runtime login, because PostgreSQL refuses `CREATE` in a
  read-only transaction even for temporary tables.
- Operator dependencies are checked because the deparser doesn't show which equality operator
  backs `NULLIF`.
- Partitioned and inheritance tables are refused rather than checked relation by relation: a
  query that names a partition, or an inheritance parent or child, applies only that
  relation's own policies.
- Role rules apply on every version and through any membership, regardless of `INHERIT` and
  `SET`. `SUPERUSER` and `BYPASSRLS` bypass RLS directly, physical replication operates outside
  row policies, and PostgreSQL reserves server file and program roles for trusted
  administrators. `CREATEROLE` had broader authority before
  [PostgreSQL 16](https://www.postgresql.org/docs/16/release-16.html); the runtime login needs
  no role administration on any version. Database ownership is not a blanket RLS bypass, but
  its administrative rights are incompatible with the restricted runtime login. A schema owner
  can [drop any table](https://www.postgresql.org/docs/18/sql-droptable.html) in its schema and
  grant itself `CREATE` again.
- `TRUNCATE`, `REFERENCES` and `TRIGGER` on a selected table fail, because row security doesn't
  limit truncation, triggers or foreign-key checks. The data grants that row security governs
  stay a consumer audit.
- The verifier certifies only declared tables. Classifying every table as selected or
  deliberately global stays a consumer model test.

Rejected alternative: hard-coding one reference expression per column type. That avoids
`TEMPORARY` but ties verification to one version's deparser output.

### Policy deployment from the model

`TenantRowSecurityInventory.ApplyAsync` deploys the policies of every table the context's model
selects, from the completed model, in one transaction on the context's connection. Deployment
is one step: `ApplyAsync` with the migration authority, then `VerifyAsync` with the runtime
login. The tenant interceptor reads no policy catalog, so runtime setup succeeds on a database
whose policies were never deployed; the verifier in the same step is the check. The
`gloaming_tenant` and `gloaming_tenant_exempt` policy names are reserved for the library
([contract and costs](../../src/Gloaming.Persistence/Gloaming.Persistence.EntityFrameworkCore.Postgres/README.md#deploy-policies-apply-then-verify)).

- The model knows each policy column's type and exempt roles, so no per-table flag is written
  by hand.
- Dropping and creating the reserved policies makes a second run leave the same catalog state,
  and the single transaction makes a refused statement leave every table unchanged.
- It needs no EF provider service replacement, migration or snapshot annotation, or
  provider-internal type, and works after `Migrate`, `EnsureCreated` or a hand-written schema.
- It never removes the policies of a table its model doesn't select, because two models may
  select different tables of one schema, as the two Wholesale Sales profiles (HTTP and reply
  processing) do. The consumer's own migration removes them.
- Row security is forced as well as enabled, so a runtime login that owns a table stays under
  the policy even when verification is skipped; the cost to data migrations is in the contract.

The contract lists what deploying from the model costs, with the migration recipes it needs.

Rejected alternatives:

- Scaffolding policies into EF migrations: a table annotation in the snapshot and migration
  operations, an `NpgsqlAnnotationProvider` override and an `NpgsqlMigrationsSqlGenerator`
  override. It replaces two EF provider services in the options of every host that generates
  or applies migrations, derives from a type in Npgsql's internal namespace, and applies table
  changes without policies, silently, when the options that apply migrations omit it.
- Explicit migration helpers that emit the policy SQL per table: a helper can't read the column
  type from the model, so every `uuid` table needs a hand-written flag, and a consumer with many
  selected tables writes one call per table.
- Comparing the deployed policies and changing only those that differ: dropping and recreating
  them in one transaction reaches the same state with less code, and the verifier already
  compares exactly.
- A one-time catalog check in the runtime interceptor: the library would inspect the consumer's
  deployed catalog on its own initiative and cache the result process-wide.

### Tenantless lanes with exempt-role policies

A lane is a distinct DbContext type for deliberate
[tenantless execution](../../CONTEXT.md), with a separate login that holds an exempt role.
`exemptRoles` on `WithRls` and `WithRlsPolicy` make `ApplyAsync` add one more permissive
policy, `gloaming_tenant_exempt`, for those roles with unconditional clauses. `UseRlsLane` sets
no tenant setting; on each connection EF opens and each transaction the lane begins, it
requires that the login holds the exempt role's privileges and bypasses no RLS, and it rejects
commands on a connection it hasn't verified. A lane requires an established
`TenantContext.Tenantless()` and a model without tenant ownership or RLS selection, and one
context type can't install both `UseRls` and `UseRlsLane`. The verifier fails when the
ordinary runtime login is a role the model declares exempt or a member of one. The consumer
binds connections
([contract](../../src/Gloaming.Persistence/Gloaming.Persistence.EntityFrameworkCore.Postgres/README.md#tenantless-lanes)).

- The exempt policy is the lane's only database authority, visible per table in the deployed
  policies and checked by the verifier.
- A misconfigured login fails at the open instead of silently reading nothing or having its
  writes rejected under the tenant policy.
- Requiring a tenantless context keeps a tenant request scope from using a lane by accident.
  Tenant contexts are unchanged: their filters and validators still call `RequireTenant()` and
  fail on a tenantless context, so lanes don't loosen ordinary ownership.
- The lane maps its tables with `ExcludeFromMigrations()`, so the tenant context's migrations
  remain the only schema owner.
- Exempt roles are unquoted lowercase names, and `public`, `none` and `pg_` names are refused
  everywhere a role is accepted: PostgreSQL reads even a quoted `"public"` in a policy's role
  list as `PUBLIC`, which would exempt every session.
- No core Persistence or Tenancy change is required: the model check uses the public
  `FindTenantOwnershipProperty`, and `TenantContext.Tenantless()` already exists.

Rejected alternatives:

- `BYPASSRLS`: it applies to every table in the database, including tables with policies
  Gloaming doesn't own, and per-table policies can't express or audit it.
- Tenantless-aware ownership filters in core, such as `context.IsTenantless || owner == tenant`,
  with validation skipped when tenantless: this couples every ordinary context to a fail-open
  runtime switch and contradicts the glossary rule that tenantless isn't unrestricted.
- One context type with a per-call `IgnoreQueryFilters` and unregistered validation: every query
  site would need the bypass, and the context type would no longer identify the lane.
- Connection-name binding in `AddPostgresRowSecurityLane`: this is consumer configuration.

## Consequences

Connection scope, adoption, policy-only selection and lanes are optional modes over the
unchanged transaction-local default, and deployment is one apply-and-verify step. Connection,
transaction and adoption state is per operation scope; only per-model validation caches are
process-wide. Tenancy and base Persistence keep their
interfaces. A consumer can adopt RLS without wrapping every read in a transaction, while
keeping atomic cross-module writes and model-derived policies. Deliberate cross-tenant work
gets a lane whose authority is visible in deployed policies and checked by the verifier. The
consumer obligations are in the
[contract](../../src/Gloaming.Persistence/Gloaming.Persistence.EntityFrameworkCore.Postgres/README.md#limits-and-consumer-obligations).
