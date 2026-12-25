# 0052: Storage verification

Date: 2026-12-24. Status: Implemented.

## Context

The consumer owns the schema ([0051](0051-persistence-model.md#the-consumer-owns-the-schema)). Gloaming
publishes DDL text for the tables that it writes with SQL, and a minor release may change that text. A
live table can then differ from what the running version needs: nobody wrote the migration, somebody
changed the table by hand, or an older text created it.

A missing column fails at the first statement that names it. Some other differences never fail. On
PostgreSQL, every store call succeeds on an outbox without its claim index. A receipt table without
its primary key no longer refuses a second receipt for one key.

## Decision

### A live table is compared with the DDL text

A verification creates a temporary table from the DDL text of the running version, reads that table
and the live one from the database's catalog, compares them and rolls back. Nothing in the database
changes. The same server describes both tables, so a verification needs no second description that could
differ from the text.

The optional EF mappings of the Messaging tables and of the command receipt table, such as
[Messaging's for PostgreSQL](../../src/Gloaming.Messaging/Gloaming.Messaging.EntityFrameworkCore.Postgres/README.md),
are for migrations only. The comparison of a table doesn't read them, and a table that such a
migration created is compared with the DDL text like any other.

The comparison looks in one direction, from the text to the live table. It accepts what the application
added, and a `tenant_key` in a Messaging table that the application made `NOT NULL`. It doesn't accept
an added column that is `NOT NULL` without a default, because the stores' inserts leave it out. The
[package guide](../../src/Gloaming.StorageVerification/README.md#what-a-verification-reports) lists
what is reported, accepted and not seen on each database.

Tenant row security is not a table and has no DDL text. Its verification makes the checks of its
[verifier](0041-postgres-tenant-row-security-scope.md#policy-only-tables-and-a-deployed-policy-verifier)
on the tables that the context's model selects.

### One message lists every difference

The differences arrive in one exception, one line each. Each line names its table or context, so it
can be read alone in a log. When every verification can run, one call shows all differences.

A verification that can't run, because of a missing right or a lost connection, has found nothing. It
is not reported as a difference: it ends the call at once with its own exception, and differences found
before it are not shown. One missing right can't be told apart: SQL Server hides a table from a login
that has no permission on it or is denied `VIEW DEFINITION`. That table is reported as missing or not
visible to the connection.

### One call verifies everything that is registered

Each registration method that takes a table records it under the method's store key.
`AddPostgresTenantRowSecurity<TContext>` records the row security of that context under `TContext`. A
record is a keyed service of the platform's dependency injection; Gloaming has no registry of its own.
`VerifyGloamingStorageAsync<TStore>` runs what is recorded under one key, and the form without a type
argument what is recorded under every key.

- **Nothing makes the call for the application.** It calls in a test, in a deployment step or at
  startup, as it chooses.
- **Every recorded verification runs,** also when several registrations name one table. A name does not
  always identify one table: `c` in schema `a.b` and `b.c` in schema `a` share theirs, so skipping an
  equal name could skip a table. The cost is that a table is compared once for each registration that
  names it. Only the report is shortened: an equal name and an equal line appear once.
- **The call returns the names of what it verified,** so that a test can notice a registration that is
  missing. It fails when nothing is registered under the key.

### Four packages, and an interface between them

`Gloaming.StorageVerification` holds the call, the comparison and the message. One package for each of
PostgreSQL, SQL Server and SQLite reads that database's catalog. They exist because the storage
packages of Messaging and CommandReceipts need the same comparison and share no other Gloaming
package, and [0049](0049-package-boundaries-without-friend-access.md) allows no copy of it. They
reference no other family, no EF and no driver.

What a package records is an `IStorageVerification`. It is an interface and not the base class of the
table comparison, because row security is not a table. It is public because packages grant each other
no friend access. It is not the provider interface that
[0050](0050-messaging-storage-seam.md#shared-sequences-and-no-provider-interface) rejects: it drives no
storage step, and it is not a supported extension point.

Weasel, Marten and Wolverine are the precedent for this seam. `Weasel.Core` has the interface
`IDatabaseSource`, Marten and Wolverine each register one in dependency injection, and the one command
`db-assert` checks the databases that all of them return.

### The application passes a connection of the runtime login

The connection is open and has no transaction. It is one of the module's runtime login, to the database
and with the search path that the module uses. A verification refuses a connection that has a
transaction, because its rollback would end the caller's work. The login matters because row security
verifies it too. Modules with databases or logins of their own take one call each.

What the login needs follows from the temporary table and the catalog queries:

| Database | What the login needs |
| --- | --- |
| PostgreSQL | `TEMPORARY` on the database, which every role has by default, and a connection that can write. Tenant row security also needs [what its verifier needs](../../src/Gloaming.Tenancy/Gloaming.Tenancy.EntityFrameworkCore.Postgres/README.md#verify-the-deployment). |
| SQL Server | `VIEW DEFINITION` on each table, in a database at compatibility level 110 or higher. The level is a choice: the query that orders the columns of an index needs it, and the stores work at every level. |
| SQLite | No right. A connection with `PRAGMA query_only` can't verify. |

## What the call covers

It covers the Messaging tables, the command receipt table and tenant row security, each when its
registration method was used. The table says what it leaves out, and whether that is a decision or a
limit of the current version.

| Left out | Kind | Reason |
| --- | --- | --- |
| Tables that Gloaming writes through EF, in the application's own model: audit entries, events, agent history and checkpoints, conversations | Decision | The application may rename them, so only its model says what is right. EF Core has two checks: `HasPendingModelChanges` finds a model change without a migration, and `GetPendingMigrationsAsync` a migration that was not applied. Neither looks at the live tables, so neither sees a change made by hand. |
| The login of a [tenantless lane](0041-postgres-tenant-row-security-scope.md#tenantless-lanes-with-exempt-role-policies) | Decision | A worker lane has another login and no registration. `VerifyLaneAsync` stays a call of its own. |
| Restrictive policies and exempt roles, for review | Decision | They are not wrong. `TenantRowSecurityInventory.VerifyAsync` returns them. |
| A store that the application constructs itself | Limit | Registration is optional, and nothing else records a table. The storage package's own method verifies that table. |
| On a table: grants, triggers, rows, and a check or unique index that is left from an older definition | Limit | The comparison looks from the DDL text to the table, and the text has none of them. A leftover can still refuse a write, so the consumer drops what a changed definition replaces. |
| The committed feed | Limit | It has no verification and no registration that could record one. Both follow in a later version. |
| Row security of a context that is not in the service provider, or that can't be created without a tenant | Limit | Only a context can build its model. The call then fails and names the context; it never passes. A model that differs between tenants does pass, but is verified only as it is without a tenant. |

## Rejected alternatives

- **DDL text alone.** The consumer compares tables by eye at every upgrade, and the differences that
  never fail stay unseen.
- **A checked-in description of each table.** It is a second description to keep equal to the text, and
  a database can print a check or an index differently in another version.
- **A statement that names every column.** It finds only the first missing column, and no type, index
  or check.
- **A version marker in the database.** It says which text somebody ran, not what the table is now.
- **A health check.** The platform's service runs checks in parallel, each in a scope of its own, so
  each would need its own connection. The ASP.NET Core endpoint runs every registered check by default,
  so a registration would create temporary tables on every probe. Every storage package would also gain
  a package reference. An application can still make the one call from a health check of its own.
- **The interface in an existing package.** None fits: `Gloaming.Json` is about JSON,
  `Gloaming.EntityFrameworkCore` would bring EF to packages without it, and receipts do not depend on
  Messaging.
- **One call per package, or a list passed to the call.** A capability that is added later and
  forgotten there would stay unverified without a sign.
- **One package that references every family.** Each application would get every family
  ([0049](0049-package-boundaries-without-friend-access.md#package-layers)).

## Consequences

- An application can find every reported difference before the first message. The verification repairs
  none: the change comes in a migration that the application owns.
- A later version can record more, as the committed feed will. An application that passed can then fail
  after an upgrade, and the release notes say so.
- The registration methods add keyed services, which a container that replaces the platform's
  [must support](../compatibility.md#registrations-record-storage-for-the-one-verification).
- A verification [owns its transactions](0051-persistence-model.md#operations-that-own-a-transaction)
  and always rolls them back.
