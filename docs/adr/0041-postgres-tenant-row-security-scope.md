# 0041: PostgreSQL tenant row security scope

Date: 2026-12-09. Status: Implemented.

## Context

`Gloaming.Tenancy.EntityFrameworkCore.Postgres` supplies optional tenant row-level security
(RLS) for consumer-owned tables. A consumer adopting RLS across several tenant-owned
contexts needs `uuid` ownership, reads outside a transaction, atomic writes across contexts,
policies on tables that other Gloaming packages configure, policies derived from the model and
deliberate tenantless work. This record states the decisions, their reasons and the rejected
alternatives. The
[package contract](../../src/Gloaming.Tenancy/Gloaming.Tenancy.EntityFrameworkCore.Postgres/README.md)
owns the setup, mechanics, checks, consumer obligations and limits; each decision links to the
section it governs.

## Decision

### Transaction-local default

The tenant setting is transaction-local by default, set by an interceptor that the capability's
registration installs, or `UseRls` on options built by hand. Every option below extends this default
without changing it
([contract](../../src/Gloaming.Tenancy/Gloaming.Tenancy.EntityFrameworkCore.Postgres/README.md#existing-operation-owner-begins-the-transaction)).

A transaction-local setting ends with the work it scopes, and the existing operation owner
already begins and ends that transaction, so the package needs no transaction owner of its own.

### `Guid` ownership on `uuid` columns

`WithRls` also accepts `Guid` ownership mapped to PostgreSQL `uuid`, and transaction setup adds
no runtime tenant-format rule
([policy shape and spelling](../../src/Gloaming.Tenancy/Gloaming.Tenancy.EntityFrameworkCore.Postgres/README.md#deploy-policies-apply-then-verify)).

Rejected alternatives:

- Casting the column (`"col"::text = setting`): the policy can't use the uuid index.
- Requiring a text ownership column: this contradicts EF's native `Guid` mapping.
- Requiring the canonical "D" `Guid` at transaction setup: it adds a runtime rule but no
  isolation, because malformed tenants already fail and other spellings only hide text rows.

### Opt-in connection-scoped reads

Reads outside a transaction are an opt-in per context type, chosen at registration with
`RlsScope.TransactionOrConnection`. The opt-in adds one record per open connection lifetime, not
a general connection-lease state machine
([contract](../../src/Gloaming.Tenancy/Gloaming.Tenancy.EntityFrameworkCore.Postgres/README.md#opt-in-connection-scope)).

The scope is a registration value rather than an argument to each `UseRls` call, so contexts of
one type can't disagree about it within an operation scope.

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

An atomic write across selected contexts uses EF's own `UseTransaction`, admitted only for a
transaction whose whole lifetime Gloaming observed through a selected owner. The check is not
optional, and there is no separate adoption API
([contract](../../src/Gloaming.Tenancy/Gloaming.Tenancy.EntityFrameworkCore.Postgres/README.md#same-tenant-adoption)).

- An opt-in flag could only turn the check's success into a rejection, so it adds no isolation.
- The adopter's commit and rollback are refused because ending the native transaction behind
  the owner would leave the owner's EF transaction pointing at a native object that Npgsql
  reuses for the next transaction.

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
configure, so those packages need no dependency on the RLS package
([contract](../../src/Gloaming.Tenancy/Gloaming.Tenancy.EntityFrameworkCore.Postgres/README.md#policy-only-tables)).

`TenantRowSecurityInventory.VerifyAsync` certifies a deployment against PostgreSQL's own
rendering of the expected policy, so the comparison doesn't depend on one server version's
deparser output
([checks and requirements](../../src/Gloaming.Tenancy/Gloaming.Tenancy.EntityFrameworkCore.Postgres/README.md#verify-the-deployment)).
`AddPostgresTenantRowSecurity<TContext>` also records these checks for the one [storage
verification](0052-storage-verification.md), which makes them on a connection that the application
passes.

Rejected alternative: hard-coding one reference expression per column type. That avoids
`TEMPORARY` but ties verification to one version's deparser output.

### Policy deployment from the model

Policies are deployed from the completed model by `TenantRowSecurityInventory.ApplyAsync`, not
written into migrations
([contract and costs](../../src/Gloaming.Tenancy/Gloaming.Tenancy.EntityFrameworkCore.Postgres/README.md#deploy-policies-apply-then-verify)).

The model already knows each policy column's type and exempt roles, so nothing is written by
hand per table, and deployment needs no EF provider service replacement, migration operation or
provider-internal type. Selecting a table does annotate the model, so EF writes the
`Gloaming:PostgresTenantRls*` annotations into the context's snapshot; they deploy nothing. For a
consumer that deploys with its own tooling, `GenerateApplyScript` returns the SQL that
`ApplyAsync` executes.

`ApplyAsync` runs in the context's current transaction, or else in one of its own. Like the other
writes with SQL, it refuses an ambient `System.Transactions` transaction, because the policies
would not roll back with it. A commit of its own that is not confirmed is reported as
`TenantRlsCommitNotConfirmedException` and not repeated, although running `ApplyAsync` again is
safe.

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

Deliberate [tenantless execution](../../CONTEXT.md) under row security uses a lane: its own
DbContext type and login, authorized by an exempt-role policy deployed from the tenant context's
model
([contract](../../src/Gloaming.Tenancy/Gloaming.Tenancy.EntityFrameworkCore.Postgres/README.md#tenantless-lanes)).

- The exempt policy is visible per table in the deployed policies and checked by the verifier.
- The lane's login is checked at deployment, not at runtime:
  `TenantRowSecurityInventory.VerifyLaneAsync` certifies that the exempt role exists and that the
  login holds its privileges and is neither a superuser nor `BYPASSRLS`. The lane is an ordinary
  context; Gloaming installs nothing on it.
- No ownership or core Tenancy change is required: `TenantContext.Tenantless()` already
  exists.

Rejected alternatives:

- `BYPASSRLS`: it applies to every table in the database, including tables with policies
  Gloaming doesn't own, and per-table policies can't express or audit it.
- Tenantless-aware ownership filters in core, such as `context.IsTenantless || owner == tenant`,
  with validation skipped when tenantless: this couples every ordinary context to a fail-open
  runtime switch and contradicts the glossary rule that tenantless isn't unrestricted.
- One context type with a per-call `IgnoreQueryFilters` and unregistered validation: every query
  site would need the bypass, and the context type would no longer identify the lane.
- A runtime lane interceptor that checks the login with a catalog query on every connection EF
  opens and every transaction the lane begins, and refuses a lane model with ownership or RLS
  selection, `UseRls` on the lane's type, a tenant-selected operation and commands on a
  connection it hasn't checked. Like the runtime catalog check rejected for policy deployment,
  the library would inspect the consumer's deployment on its own initiative, here at a round trip
  per open and per transaction, and it still missed the transactions the outbox dispatcher
  begins with ADO.NET ([0050](0050-messaging-storage-seam.md)). Its other checks guard against
  the consumer's own code. The database already fails closed for a login without the exempt
  role: it gets permission errors or reads no rows and has its writes rejected. What is lost is
  detection when the host skips verification or a lane login changes after it: such a login
  fails without naming the cause, and a login that becomes a superuser or `BYPASSRLS` skips row
  security on every table instead of being refused at the open.
- Connection-name binding in a lane registration: this is consumer configuration.

## Consequences

Connection scope, adoption, policy-only selection and lanes are optional modes over the
unchanged transaction-local default, and policies come from the model. Core Tenancy and
tenant ownership keep their interfaces. A consumer can adopt RLS without wrapping every read in
a transaction, while keeping atomic writes across contexts and model-derived policies. Deliberate
cross-tenant work gets a lane whose authority is visible in deployed policies and checked by the
verifier, and whose login is certified at deployment. The consumer obligations are in the
[contract](../../src/Gloaming.Tenancy/Gloaming.Tenancy.EntityFrameworkCore.Postgres/README.md#limits-and-consumer-obligations).
