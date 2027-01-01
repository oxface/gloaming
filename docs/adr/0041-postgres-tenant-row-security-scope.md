# 0041: PostgreSQL tenant row security scope

Date: 2026-12-09. Status: Implemented.

## Context

`Gloaming.Tenancy.EntityFrameworkCore.Postgres` supplies optional tenant row-level security (RLS) for
consumer-owned tables. A consumer that adopts it across several contexts needs ownership by `uuid`, reads
outside a transaction, atomic writes across contexts, policies on tables that other Gloaming packages
configure, policies derived from the model and deliberate tenantless work. The
[package README](../../src/Gloaming.Tenancy/Gloaming.Tenancy.EntityFrameworkCore.Postgres/README.md) has the
setup, the checks and the consumer's obligations; each decision links to its section.

## Decision

### Transaction-local default

An interceptor sets the tenant for one transaction
([contract](../../src/Gloaming.Tenancy/Gloaming.Tenancy.EntityFrameworkCore.Postgres/README.md#the-transaction-carries-the-tenant)).
Such a setting ends with the work that it scopes, and the operation already begins and ends that
transaction, so the package needs no owner of transactions. Every option below extends this default without
changing it.

### `Guid` ownership on `uuid` columns

`HasRls` also accepts a `Guid` owner mapped to `uuid`
([tenant-owned tables](../../src/Gloaming.Tenancy/Gloaming.Tenancy.EntityFrameworkCore.Postgres/README.md#tenant-owned-tables)).
Rejected alternatives:

- Casting the column (`"col"::text = setting`): the policy can't use the uuid index.
- Requiring a text ownership column: this contradicts EF's native `Guid` mapping.
- Requiring the canonical "D" form when the transaction begins: it adds a rule at run time but no
  isolation, because malformed tenants already fail and other spellings only hide text rows.

### Opt-in connection-scoped reads

A context type can opt in to reads outside a transaction
([contract](../../src/Gloaming.Tenancy/Gloaming.Tenancy.EntityFrameworkCore.Postgres/README.md#opt-in-connection-scope)).
The choice belongs to the registration and not to each `UseRls` call, so contexts of one type can't
disagree within an operation. Rejected alternatives:

- A helper that begins a transaction or joins the current one: with connection scope, reads don't need it,
  and "commit only if owned" adds a second, ambiguous owner beside EF's.
- Prefixing each command with `set_config`: the interceptor would rewrite SQL.
- Setting up a connection that the caller opened: the package can't observe its lifetime or its reset.
- Relying on a `RESET` when the connection closes: it can fail or be cancelled, with no supported way to
  discard the connection.

### Same-setting, same-tenant adoption

Contexts share one atomic write through EF's own `UseTransaction`, and only for a transaction whose whole
lifetime Gloaming observed through a protected owner
([contract](../../src/Gloaming.Tenancy/Gloaming.Tenancy.EntityFrameworkCore.Postgres/README.md#same-tenant-adoption)).
The owner may be a context of another operation scope: the record of begun transactions belongs to the
application's service provider, and a join compares the tenant of its own scope with the tenant that the
transaction began with. Only the owner ends it. If the adopter could, the owner's EF transaction would still
point at a native object that Npgsql reuses for the next transaction. Rejected alternatives:

- Accepting any transaction whose setting equals the tenant: this admits reused native objects and
  transactions whose beginning Gloaming never saw.
- A second setting as a marker: it can be forged like the first, and it doesn't bind the adopter to one
  lifetime either.
- An opt-in flag for adoption: it could only turn a successful check into a refusal, so it adds no
  isolation.
- Refusing every non-owner's commit through a record of owners: it closes one of several routes to the same
  state, and would judge contexts that never asked for row security. The record that adoption reads is
  accepted because it is asked only about a protected context's own transaction or join, belongs to one
  service provider and not to the process, keeps no context alive, and can only refuse a join, never admit
  another tenant.
- State shared by the participants, such as a count or a coordinated commit: the owner already decides the
  outcome.

### Policy-only tables and a deployed-policy verifier

`HasRlsPolicy` selects a table that only its deployed policy scopes, on any `EntityTypeBuilder`
([contract](../../src/Gloaming.Tenancy/Gloaming.Tenancy.EntityFrameworkCore.Postgres/README.md#policy-only-tables)).
The consumer applies it to entities that other Gloaming packages configure, so those packages need no
dependency on this one.

For the tables that `HasRlsPolicy` selects, the row security package compares the key of each added or changed
row with the current tenant before a save
([what a save compares](../../src/Gloaming.Tenancy/Gloaming.Tenancy.EntityFrameworkCore.Postgres/README.md#what-a-save-compares)).
It makes the comparison because it knows both the selected tables and the tenant, so the packages that own the
records need no dependency on it. Reads, deleted rows, keys that the database supplies and writes that don't go
through the change tracker stay with PostgreSQL.

`TenantRls.VerifyAsync` compares a deployed policy with PostgreSQL's own rendering of the expected one
([checks](../../src/Gloaming.Tenancy/Gloaming.Tenancy.EntityFrameworkCore.Postgres/README.md#verify-the-deployment)).
A reference expression for each column type was rejected: it would need no `TEMPORARY` right, but would tie
the check to the text that one server version prints. The same checks run in the one
[storage verification](0052-storage-verification.md).

### Policy deployment from the model

`TenantRls.ApplyAsync` deploys the policies from the completed model, and no migration contains them
([contract](../../src/Gloaming.Tenancy/Gloaming.Tenancy.EntityFrameworkCore.Postgres/README.md#deploy-policies-apply-then-verify)).
The model knows each column's type and the exempt roles, so nothing is written by hand for each table, and
no EF service is replaced. A consumer with its own deployment tooling gets the same SQL as text.

`ApplyAsync` runs in the context's current transaction or in one of its own. It refuses an ambient
transaction, because the policies would not roll back with it, and it reports a commit of its own that isn't
confirmed instead of repeating it. Rejected alternatives:

- Scaffolding policies into EF migrations: it replaces two EF services in every host that generates or
  applies migrations, derives from an internal type of Npgsql's provider, and silently creates tables
  without policies when the options that apply migrations omit it.
- Migration helpers for each table: a helper can't read the column type from the model, so each `uuid`
  table needs a flag written by hand.
- Changing only the policies that differ: dropping and creating them in one transaction reaches the same
  state with less code, and the verifier already compares exactly.
- A check of the catalog by the interceptor at run time: the library would inspect the consumer's
  deployment on its own initiative and cache the result for the process.

### Tenantless lanes with exempt-role policies

Deliberate [tenantless execution](../../CONTEXT.md) uses a lane: a context type and login of its own, which
an exempt-role policy admits
([contract](../../src/Gloaming.Tenancy/Gloaming.Tenancy.EntityFrameworkCore.Postgres/README.md#tenantless-lanes)).
The exemption is visible for each table in the deployed policies, and the verifier checks it. The lane's
login is checked at deployment by `VerifyLaneAsync` and not at run time: Gloaming installs nothing on a
lane. Rejected alternatives:

- `BYPASSRLS`: it applies to every table of the database, also to tables with policies that Gloaming
  doesn't own, and no policy shows it.
- Ownership filters in core Tenancy that let a tenantless operation pass: this couples every ordinary
  context to a switch that fails open, and contradicts the glossary, where tenantless isn't unrestricted.
- One context type that ignores the query filter for each call: every query would need the bypass, and the
  type would no longer identify the lane.
- An interceptor that checks the lane's login at every open and transaction: it inspects the consumer's
  deployment on its own initiative, at a round trip each, and misses the transactions that the outbox
  dispatcher begins with ADO.NET. Without the exempt role a login already gets a permission error, or reads no
  rows and has its writes rejected. What is lost is the clear message, and the refusal of a lane login that
  later becomes a superuser or gets `BYPASSRLS`.
- Binding a lane's registration to a connection name: this is the consumer's configuration.

## Consequences

- A consumer can adopt row security without a transaction around every read and keep atomic writes across
  contexts. Core Tenancy and tenant ownership keep their interfaces.
- Work across tenants has an authority that the deployed policies show, on a login that is checked at
  deployment.
- A login change after the last verification goes unnoticed until the next one. The consumer's
  [obligations](../../src/Gloaming.Tenancy/Gloaming.Tenancy.EntityFrameworkCore.Postgres/README.md#limits-and-consumer-obligations)
  are in the README.
