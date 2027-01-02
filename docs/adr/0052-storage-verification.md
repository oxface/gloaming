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
and the live one from the database's catalog, compares them and rolls back. The same server describes both
tables, so a verification needs no second description that could differ from the text. Two column names are
the same when the database holds them equal, also inside a check or an index filter, because the stores then
find the column. A table that a migration created from an optional EF mapping is compared in the same way.

The comparison looks in one direction, from the text to the live table, because the application may add
what it likes as long as the stores' inserts still work. The
[package README](../../src/Gloaming.StorageVerification/README.md#what-a-verification-reports) lists what is
reported, accepted and not seen on each database.

Tenant row security is not a table and has no DDL text. Its verification makes the checks of its
[verifier](0041-postgres-tenant-row-security-scope.md#policy-only-tables-and-a-deployed-policy-verifier).

### One message lists every difference

The differences arrive in one exception, one line each, and each line names its table or context, so that it
can be read alone in a log. A verification that can't run, because of a missing right or a lost connection,
has found nothing. It is therefore not reported as a difference: it ends the call at once with its own
exception.

### One call verifies everything that is registered

Each registration method that takes a table records it under the method's store key, and
`AddPostgresTenantRls<TContext>` records the row security of its context. `AddPostgresTenantRlsLane<TStore>`
records the login of a [tenantless lane](0041-postgres-tenant-row-security-scope.md#tenantless-lanes-with-exempt-role-policies)
under a store key of its own, because a lane has another login and connection than the tenant contexts. A record is a keyed service of the
platform's dependency injection; Gloaming has no registry of its own. `VerifyGloamingStorageAsync` runs what
is recorded under one key or under all.

- **Nothing makes the call for the application.** It calls in a test, in a deployment step or at
  startup, as it chooses.
- **Every recorded verification runs,** also when several registrations name one table. A name does not
  always identify one table, so skipping an equal name could skip a table. The cost is a repeated comparison.
- **The call returns the names of what it verified,** so that a test can notice a registration that is
  missing. It fails when nothing is registered under the key.

### Four packages, and an interface between them

`Gloaming.StorageVerification` holds the call, the comparison and the message, and one package for each
database reads its catalog. They exist because the storage packages of Messaging and CommandReceipts need the
same comparison, and [0049](0049-package-boundaries-without-friend-access.md) allows no copy of it. They
reference `Gloaming.AdoNet`, no other family, no EF and no driver.

What a package records is an `IStorageVerification`. It is an interface and not the base class of the
table comparison, because row security is not a table. It is public because packages grant each other
no friend access. It is not the provider interface that
[0050](0050-messaging-storage-seam.md#shared-sequences-and-no-provider-interface) rejects: it drives no
storage step, and it is not a supported extension point. Marten and Wolverine are the precedent: each
registers an interface of `Weasel.Core`, and one command checks the databases of both.

### The application passes a connection of the runtime login

The connection is open and has no transaction, because a rollback would end the caller's work. The login
matters because row security verifies it too. Modules with databases or logins of their own take one call
each. The [rights that the login needs](../../src/Gloaming.StorageVerification/README.md#what-it-needs)
follow from the temporary table and the catalog queries.

SQL Server needs compatibility level 110 or higher for a verification, although the stores work below it.
That was a choice for a simpler query. Below it, the verification ends with an exception that names the level.

## What the call covers

It covers the Messaging tables, the command receipt table, tenant row security and the login of a tenantless
lane, each when its registration method was used. It leaves these out by decision:

- **Tables that Gloaming writes through EF.** The application may rename them, so only its model says what is
  right, and [EF Core has checks of its own](../../src/Gloaming.StorageVerification/README.md#what-it-doesnt-cover).
- **A unique index, check or trigger of the application's** that can refuse a write. The application owns it,
  and a harmless one would fail the call.
- **Restrictive policies and exempt roles**, which are not wrong. `TenantRls.VerifyAsync` returns them for
  review.

These are limits:

- **A store that the application constructs itself.** Nothing records it, so the application calls the
  storage package's own method for that table.
- **Grants, triggers and rows of a table, and a check or unique index left from an older definition.** The
  DDL text has none of them. A leftover can still refuse a write, so the consumer drops what a changed
  definition replaces.
- **The committed feed**, which has neither a verification nor a registration.
- **Row security of a context that can't be created without a tenant.** Only a context can build its model.
  The call then fails and names the context; it never passes. A model that differs between tenants is
  verified only as it is without one.

## Rejected alternatives

- **DDL text alone.** The consumer compares tables by eye at every upgrade, and the differences that
  never fail stay unseen.
- **A checked-in description of each table.** It is a second description to keep equal to the text, and
  a database can print a check or an index differently in another version.
- **A statement that names every column.** It finds only the first missing column, and no type, index
  or check.
- **A version marker in the database.** It says which text somebody ran, not what the table is now.
- **A health check.** The platform runs health checks in parallel, so each would need its own connection, and
  its endpoint runs every registered check by default, so a registration would create temporary tables on
  every probe. Every storage package would also gain a package reference. An application can still make the
  one call from a health check of its own.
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
- A later version can record more. An application that passed can then fail after an upgrade, and the
  release notes say so.
- The registration methods add keyed services, which a container that replaces the platform's
  [must support](../upgrading.md#storage-verification).
- A verification [owns its transactions](0051-persistence-model.md#operations-that-own-a-transaction)
  and always rolls them back.
