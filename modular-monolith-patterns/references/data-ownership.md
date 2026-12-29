# Data ownership

Each module owns its data. Other modules reach it only through the module's Contracts. By default
the database refuses a module's role on another module's tables. It does not refuse a view or a
foreign key across modules, so the rules below exclude them and review has to catch them.

## A schema and a role per module

Give every module a native DbContext, owned schema, migration history and named connection.
A shared physical PostgreSQL instance/database is a deliberate deployment choice; it does not
create a shared context or cross-module unit of work. Separate databases are appropriate when the
application's isolation requirements call for them.

By default, each module also connects with a restricted runtime role of its own. That role:

- has rights on its own schema only, and only those its operations use;
- owns no schema or table, because an owner can change the schema, and PostgreSQL does not apply
  row security to a table's owner unless the table forces it;
- is not a superuser and does not have `BYPASSRLS`.

```sql
CREATE ROLE orders_app LOGIN NOSUPERUSER NOBYPASSRLS NOINHERIT;
GRANT USAGE ON SCHEMA orders TO orders_app;
GRANT SELECT, INSERT, UPDATE ON orders.orders TO orders_app;

-- Connected as orders_app:
SELECT count(*) FROM stock.items; -- ERROR: permission denied for schema stock
```

A host that needs less than another gets its own role for the same module. The Migrator creates the
roles and grants; each module declares its own. Hosts supply configuration and select setup
operations; modules own schema-specific SQL. Keep setup credentials separate from runtime
credentials.

[`WorkerLogins`](https://github.com/oxface/gloaming/blob/main/samples/Wholesale/Worker/WorkerLogins.cs)
is a compiled example: one login per module, with exact grants, and a check before any business work
that refuses a login holding more or less. It lists the grants in the host, which is one of the
[sample's differences](gloaming.md#reference-application).

One login for all modules is an accepted start for a small team. Record it as a choice, because
then only tests and review keep SQL inside its module's schema.

## Tables and migrations

Every table of a module, Gloaming's included, is created by the module's own migration. Nothing
creates or changes a table at startup. Where the migration takes the table from depends on who
writes the rows:

| Rows | Written | The migration takes the table from |
| --- | --- | --- |
| The module's own, projections included | By the module | The module's EF model |
| Audit entries, events with their inline state, agent and conversation records | By Gloaming through EF Core | The same EF model, in which the module maps them |
| Messages, workflows, scheduled work, command receipts | By Gloaming with SQL, [on the transaction the module passes](https://github.com/oxface/gloaming/blob/main/src/Gloaming.Messaging/Gloaming.Messaging.Postgres/README.md#transactions-and-isolation) | The storage package's DDL text |

For example, Orders maps its order rows, and copies the text for its outbox into the same migration
as a literal. The text of a later release then
[never changes an applied migration](https://github.com/oxface/gloaming/blob/main/src/Gloaming.Messaging/Gloaming.Messaging.Postgres/README.md#tables).

EF's query filters and save checks do not see rows written with SQL; database grants and row
security do. Gloaming derives a tenant policy from the EF model, so a table that needs one must be in
the model:

- Map only its key and its tenant column, and exclude it from migrations.
  [`RlsContextProcessingTests`](https://github.com/oxface/gloaming/blob/main/tests/ContextComposition.Tests/RlsContextProcessingTests.cs)
  maps an inbox and an outbox this way, in `MapTenant`.
- Or map it in full, so that the migration takes it from the model. Gloaming has an optional mapping
  package for the
  [messaging tables](https://github.com/oxface/gloaming/blob/main/src/Gloaming.Messaging/Gloaming.Messaging.EntityFrameworkCore.Postgres/README.md#row-security)
  and for the
  [receipts table](https://github.com/oxface/gloaming/blob/main/src/Gloaming.CommandReceipts/Gloaming.CommandReceipts.EntityFrameworkCore.Postgres/README.md#row-security).
  Sales maps its receipts table with the second one in Wholesale.

Mapping alone protects nothing. Either way:

- **Select the policy** with [`HasRlsPolicy`](https://github.com/oxface/gloaming/blob/main/src/Gloaming.Tenancy/Gloaming.Tenancy.EntityFrameworkCore.Postgres/README.md#policy-only-tables),
  or with `HasRls` where the entity has tenant ownership. A table that is not selected gets no
  policy, and the policy verification does not check it.
- **Set up the context once,** with the tenant setting and the
  [registration](https://github.com/oxface/gloaming/blob/main/src/Gloaming.Tenancy/Gloaming.Tenancy.EntityFrameworkCore.Postgres/README.md#registration)
  that passes the tenant to PostgreSQL.
- **Deploy the policies** after the migrations, then verify them with the runtime login
  ([apply, then verify](https://github.com/oxface/gloaming/blob/main/src/Gloaming.Tenancy/Gloaming.Tenancy.EntityFrameworkCore.Postgres/README.md#deploy-policies-apply-then-verify)).
- **Write the tenant's key in every row.** A row without one is hidden, and inserting one is
  refused. For a receipt, the whole scope key must be the tenant's key.

A tenant policy on the outbox also applies to its dispatcher. Give the dispatcher a login that the
policies admit: on a `UseRls` context under the default scope it
[finds no work](https://github.com/oxface/gloaming/blob/main/src/Gloaming.Messaging/Gloaming.Messaging.EntityFrameworkCore/README.md#transactions-from-the-context).

## Read another module's data

Use business IDs in another module's data rather than cross-module EF navigation or database
foreign keys. To combine data from several modules, for example for one screen:

1. Call the Contracts of each module, and combine the results in the host.
2. When that is too slow, let the module that needs the data keep
   [its own copy](projections.md#keep-a-copy-of-another-modules-data): a table in its own schema
   with only the columns it needs, filled from the other module's [messages](messaging.md). The copy
   can be out of date, so a decision that needs the current value asks the owning module.

## No views across modules

Do not create a view in one module's schema over another module's tables. By default a view reads
with its owner's rights, not the caller's. A role that is refused on `stock.items` still reads it
through such a view. It even reads every tenant's rows when the same role owns the view and the
table, and row security is enabled but not forced. With `security_invoker` the caller's rights
apply, and the view then needs exactly the grant that the module boundary withholds.

## The reporting role

A module's data is reached through its Contracts, and for reports also through one read-only role,
which may read the schemas of several modules. Business code never uses that role. Grant it `USAGE`
on those schemas and `SELECT` on the tables it reports on, and nothing else.

Under tenant row security that role sees no rows until a policy admits it. Give it a read policy on
each table it reports on, never `BYPASSRLS`:

```sql
CREATE POLICY reporting_read ON stock.items FOR SELECT TO reporting USING (true);
```

Tables that use Gloaming's PostgreSQL row security need another form, because its verifier refuses
additional permissive policies. Declare the role there as an
[exempt role](https://github.com/oxface/gloaming/blob/main/src/Gloaming.Tenancy/Gloaming.Tenancy.EntityFrameworkCore.Postgres/README.md#tenantless-lanes).
That policy covers every command, so only the grants keep the role to reading.

## No transaction across modules

One transaction never spans two modules, also when their schemas share a database. Same-process
calls that commit independently do not create atomicity. Gloaming's
[same-tenant adoption](https://github.com/oxface/gloaming/blob/main/src/Gloaming.Tenancy/Gloaming.Tenancy.EntityFrameworkCore.Postgres/README.md#same-tenant-adoption)
joins two contexts in one transaction. It is meant for contexts of one module and is not the way to
write across modules.

- If both changes must happen or neither, the two modules are one: merge them.
- If the second change may follow later, hand it over [durably](messaging.md).
