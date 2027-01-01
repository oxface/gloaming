# Gloaming.Tenancy.EntityFrameworkCore.Postgres

PostgreSQL row security for tenants, from the EF model: policies on the tables you select, the operation's
tenant set on each transaction, and a check of what is deployed.

## When to use it

- Tenants share tables in PostgreSQL, and you want the database to refuse another tenant's rows, also for
  raw SQL, bulk statements and queries without the EF filter.
- The application can run with a restricted login of its own, apart from the login that owns the tables and
  migrates them. Row security protects nothing from a login that bypasses it.

**It isolates tenants and authenticates none.** The policies compare a row with a PostgreSQL setting, and
whoever holds the runtime login can set it to any tenant. Your application decides who may work in a tenant,
and what they may do there.

## Install

```bash
dotnet add package Gloaming.Tenancy.EntityFrameworkCore.Postgres
```

It brings [`Gloaming.Tenancy`](../Gloaming.Tenancy/README.md), the
[EF ownership filter and save guard](../Gloaming.Tenancy.EntityFrameworkCore/README.md),
[`Gloaming.AdoNet` and `Gloaming.AdoNet.Postgres`](../../Gloaming.AdoNet/README.md),
[`Gloaming.StorageVerification`](../../Gloaming.StorageVerification/README.md) and Npgsql with its EF
provider.

## Example

Select a table in the model, and register the context:

```csharp
public sealed class NotesContext(
    DbContextOptions<NotesContext> options, ITenantContextAccessor tenancy) : DbContext(options)
{
    private string RequiredPartition => tenancy.Current.RequireTenant().Value;

    public DbSet<Note> Notes => Set<Note>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasRlsSetting("consumer.partition_key");
        modelBuilder.Entity<Note>()
            .ToTable("notes", "workspace")
            .HasTenantOwnership(row => row.Partition, () => RequiredPartition)
            .HasRls();
    }
}

services.AddTenantContext();
services.AddDbContext<NotesContext>(options => options.UseNpgsql(runtimeConnection));
services.AddTenantOwnershipSaveGuard<NotesContext>();
services.AddPostgresTenantRls<NotesContext>();
```

Work in a transaction, in a scope whose tenant is initialized:

```csharp
await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
var notes = await database.Notes.ToArrayAsync(cancellationToken); // Only this tenant's rows.
await database.SaveChangesAsync(cancellationToken);
await transaction.CommitAsync(cancellationToken);
```

**This protects nothing in the database yet.** [Deploy the policies, then verify
them](#deploy-policies-apply-then-verify), after every migration.

## Guides

| Subject | Use it for | What it costs or asks |
| --- | --- | --- |
| [Tenant-owned tables](#tenant-owned-tables) | A table with EF tenant ownership | A restricted runtime login and a deployment step |
| [Policy-only tables](#policy-only-tables) | A table that another Gloaming package configures: audit, agent history and checkpoints, conversations | No EF filter. A save refuses another key than the tenant's; a read finds nothing under one. Rows with NULL are hidden |
| [The transaction carries the tenant](#the-transaction-carries-the-tenant) | The default | Every command of the context needs a transaction, reads too |
| [Opt-in connection scope](#opt-in-connection-scope) | Reads outside a transaction | One more round trip for each connection that EF opens; no transaction or statement pooler |
| [Same-tenant adoption](#same-tenant-adoption) | One atomic write by two contexts on one connection | Only the owner ends the transaction |
| [Deploy policies](#deploy-policies-apply-then-verify) | After every migration | Run by the owner of the tables. `dotnet ef` writes no policies |
| [Verify the deployment](#verify-the-deployment) | After deploying, and at startup if you like | A writable endpoint, and `TEMPORARY` for the runtime login |
| [In the one storage verification](#in-the-one-storage-verification) | Checking the policies with the module's other Gloaming tables | A context that can be created without a tenant |
| [Tenantless lanes](#tenantless-lanes) | Work that crosses tenants on purpose | A context type, a login and an exempt role of its own |

All of them share the [limits and consumer obligations](#limits-and-consumer-obligations).
**Follow [Row security with a second context](../docs/row-security-second-context.md) before two contexts share
a transaction and before you deploy a lane.** This page only summarizes both. [ADR 0041](../../../docs/adr/0041-postgres-tenant-row-security-scope.md) has the reasons and the
rejected alternatives. [Sales in the Wholesale
sample](../../../samples/Wholesale/Api/README.md#restricted-logins-and-sales-row-security) runs with
restricted logins and row security.

## Select the tables

`HasRlsSetting` declares the context's one setting, which the policies of all its tables read: a lowercase
name with a dot in it, such as `app.tenant_id`. A later call replaces the name. A model that selects a table
without a setting, or with a column type that isn't supported, fails with `InvalidOperationException` at its
first transaction, save, command or deployment, and in [connection scope](#opt-in-connection-scope) when EF
opens the connection, before any SQL runs.

A selected entity has [one of the mappings that ownership
supports](../Gloaming.Tenancy.EntityFrameworkCore/README.md#supported-mappings), also where it declares no
ownership: an ordinary entity with a table of its own, whose complex values are in its columns or in JSON. A
policy protects only its own table. Rows in another table, such as those of a related entity, need their
own selection, and an entity with owned types in a separate table is refused.

### Tenant-owned tables

`.HasTenantOwnership(...).HasRls()` keeps the EF filter and the save guard and adds the policy. The owner is
not nullable, has no value converter, and is one of:

- a `string` on `text` or `character varying`. The blank-padded `character` is refused, because trailing
  spaces tell keys apart;
- a `Guid` on `uuid`. Parse the operation's tenant in the member that the filter reads:

  ```csharp
  private Guid RequiredTenant => Guid.Parse(tenancy.Current.RequireTenant().Value);
  ```

### Policy-only tables

Some tables are kept apart by their policy alone, without EF ownership: those of Gloaming's audit, agent and
conversation packages. Select the policy's column on the builder that the package returns:

```csharp
modelBuilder.ConfigureAudit("workspace", "history")
    .HasRlsPolicy(nameof(AuditRecord.TenantKey));
modelBuilder.ConfigureAgentHistory("workspace")
    .HasRlsPolicy(nameof(AgentHistorySnapshot.PartitionKey));
```

`HasRlsPolicy(propertyName)` works on any `EntityTypeBuilder`. The property has the types above and may be
nullable. It adds **no EF filter**, and a save compares the key [as described below](#what-a-save-compares).
The table uses the context's one setting, and it makes the context a protected one like `HasRls` does, so its
reads fail without a transaction too, unless the context opts in to [connection
scope](#opt-in-connection-scope).

- **A row whose column is NULL is invisible, and inserting one is refused.** Audit rows without a
  `tenant_key` disappear when the policy is deployed. Fill in or remove them before; afterwards the runtime
  login can't reach them, only a [tenantless lane](#tenantless-lanes).
- **A text column must hold exactly the text of the setting**, which is the current `TenantId.Value`. Rows
  with any other text are hidden. So give agent and conversation stores the tenant's exact text as the
  `PartitionKey`, in every context that uses the setting, for example `tenantGuid.ToString("D")` where tenant
  IDs are created so.
- **A read with another key returns nothing,** and no error says why: the history, checkpoint or transcript
  looks empty. Only a save compares the key.
- **A `uuid` column** compares the value, so any spelling matches that PostgreSQL reads as the same `uuid`. It
  doesn't read every .NET format: `ToString("P")`, with parentheses, fails. Use one spelling here too.

#### What a save compares

Before `SaveChanges` or `SaveChangesAsync` sends a statement, it compares the policy property of each added or
changed row of these tables with the current tenant, as the policy does. Where they differ, it throws
`InvalidOperationException`, which names the entity, the property and `TenantId.Value`, and neither value.
Nothing was saved, and the same context can save again with the right key, unless another feature of it asks for
a new scope after an error, as event reactions do
([failures of a save](../../Gloaming.EntityFrameworkCore/README.md#failures-transactions-and-other-interceptors)).

| Row | What is compared |
| --- | --- |
| Added | The key that the insert contains. A null key is refused |
| Changed | The key, if the update writes it or if it is part of the primary key. A row that you attached without its key is left to the policy |
| Deleted | Nothing. Under another key PostgreSQL finds no row, and EF throws `DbUpdateConcurrencyException` |

- **A key that the database supplies is not compared,** if the model says so, as `HasDefaultValueSql` does, and
  you leave the property unset. Map a key that a trigger fills in with `ValueGeneratedOnAdd`. Otherwise the save
  sees a null key and refuses it.
- **An interceptor of yours that sets the key has to run first.** Register every save capability of the context
  after `AddDbContext`: row security, the save guards, such as `AddAuditSaveGuard`, and event reactions. The first
  of them decides when all of them run, so one that stands before `AddDbContext` is enough to refuse the save. On
  options that you build by hand, call `UseRls` and `UseGloamingSaveCoordinator` after `AddInterceptors`
  ([the order of a save](../../Gloaming.EntityFrameworkCore/README.md#registration)).
- **The comparison also runs where no policy is deployed,** because it reads only the model.
- **It sees only what the change tracker saves.** `ExecuteUpdate`, `ExecuteDelete`, SQL and bulk writes, and a
  context without the interceptor, meet only the policy in the database. The comparison doesn't replace it.

On [tenant-owned tables](#tenant-owned-tables) the save guard for ownership compares the owner instead, and
throws its own exception.

## Registration

`AddPostgresTenantRls<TContext>()` installs an interceptor and the
[save coordinator](../../Gloaming.EntityFrameworkCore/README.md#registration) on the options that EF's
dependency injection builds for the context. The save coordinator then requires a registration for every
save capability that the model declares. A second registration for one context type throws
`InvalidOperationException`. Calling `UseRls` again on the same options changes nothing.

- **Use scoped `AddDbContext`.** The interceptor belongs to one operation. Pooled contexts, singleton
  factories and options shared between operations are not supported
  ([why](../../Gloaming.EntityFrameworkCore/README.md#lifetimes-and-pools)).
- **Options that you build by hand** need `options.UseRls<NotesContext>(provider)`, with the operation's
  scoped provider. It fails without the registration.
- **Without the interceptor, nothing sets the tenant and nothing guards the commands.** A save names a missing
  registration only [where the save coordinator is
  installed](../../Gloaming.EntityFrameworkCore/README.md#saves-that-no-guard-checks), and nothing reports
  it for reads. Under deployed policies the restricted login then reads no rows, its inserts are refused, and
  its updates and deletes match no row.

## The transaction carries the tenant

When EF begins a transaction on a protected context, the interceptor sets the operation's tenant in it before
`BeginTransactionAsync` returns, with `set_config(setting, tenant, true)`, and checks that the database returned
that tenant. You make no call for it and begin and end the transaction as usual. If setting the tenant fails or is
cancelled, the new transaction is rolled back and disposed. After that, a failure in your own work is yours to
roll back. When PostgreSQL reports another failure of that statement after you cancelled,
`BeginTransactionAsync` throws `OperationCanceledException` with your token. The original is inside:
read it before you try again, because it can be an unrelated database error.

**Unless the context opts in to [connection scope](#opt-in-connection-scope), every EF command of it needs that
transaction:** reads, bulk and raw SQL, saves, and queries of its global tables. Without one the command fails
with `InvalidOperationException` before it reaches the database, instead of returning no rows. A command on another connection, or with another transaction than the
context's current one, is refused too. A context that selects no table needs neither a tenant nor a transaction.

- **The value ends with the transaction,** by commit or rollback, also when the connection stays open. The
  next transaction sets it again. Rolling back to a savepoint keeps it.
- **A setting that already has a value is refused,** such as one from `ALTER ROLE ... SET` or left by other
  SQL on the session. Don't change the setting or the tenant while the operation runs.
- **To retry,** run the whole operation again in a new transaction, from fresh state.
- **Objects on the search path can't replace the check:** the functions, operators and collation that these
  statements use are named with their schema.

ADO.NET commands that you run yourself are not checked. Use the context's transaction, or in
[connection scope](#opt-in-connection-scope) the connection that EF opened, and don't change its setting or end it
behind EF. If you set the tenant yourself, without EF, call `pg_catalog.set_config(setting, tenant, true)` with
parameters on your own transaction. Nothing then refuses an existing value, checks the pool's reset, or guards the
commands.

`No Reset On Close=true` in the connection string works here, because the tenant ends with its transaction,
and Npgsql rolls back an open one when the connection closes. But whatever your own SQL leaves on the
session, such as a role, a search path or a temporary table, then stays for the next operation, of any
tenant. If your SQL left a value in the tenant setting itself, the next protected context fails when it
begins a transaction, but an unprotected context or an ADO.NET command would run as that tenant.

## Opt-in connection scope

A context type whose reads run outside a transaction opts in at its registration:

```csharp
services.AddPostgresTenantRls<NotesContext>(RlsScope.TransactionOrConnection);

// No transaction: EF opens the connection, and the tenant is set until it closes.
var notes = await database.Notes.ToArrayAsync(cancellationToken);
```

When EF opens a connection for the context, the interceptor sets the tenant for that connection's session and
checks the value that the database returns. It refuses a setting that already has a value, and closes the
connection if that fails or is cancelled. You get the same exception
[as from a transaction](#the-transaction-carries-the-tenant). Reads, bulk statements and raw SQL
then run on the open connection without a transaction, under the same policies.

- **Saves still need a transaction.** One begun on such a connection sets the tenant for itself as usual, and
  its end leaves the session's value in place. A transaction begins with the setting missing or empty, or with
  the value that the interceptor set on this connection for the same tenant. Any other value is refused.
- **It costs one round trip for each connection that EF opens.** Without a transaction EF opens one for each
  query. Open the connection once with `OpenConnection` to pay once.
- **Only connections that EF opens qualify.** On a connection that you opened, commands still need a
  transaction. The exception is one that EF opened for another context of the same type in the same
  operation, for the same tenant. A connection that you pass closed is opened by EF and qualifies. Once a
  connection closes, by any route, it no longer qualifies, also when you reopen it yourself.
- **Every open needs the operation's tenant,** so a tenantless operation fails there, and not at its first
  command.
- **`No Reset On Close=true` is refused** when EF opens the connection. A connection that you opened accepts it,
  for a transaction only.
- **Ambient transactions are refused:** one that is current makes the open fail, and once you enlist one with
  `Database.EnlistTransaction`, the context's EF commands are refused.
- **Don't use a transaction or statement pooler,** such as PgBouncer in those modes. It would carry the
  setting to other clients, and Gloaming can't detect it.

Tenants stay apart in Npgsql's pool because Npgsql resets a session before its next use, and because a value
that is still there is refused. Until that next use, the value stays on the idle session. Gloaming doesn't promise
that a physical connection whose reset fails is discarded.

## Same-tenant adoption

Two protected contexts can write in one transaction when they share a connection, a setting and a tenant: one
begins the transaction, and the other joins it with EF's `UseTransaction`. It is meant for contexts of one
module, in one operation scope or in several, such as one for each message of a batch.

- **Accepted:** a transaction that a protected context of the same application service provider began, in any
  scope, that is still open, and whose setting name and tenant are those of the joining context's scope.
- **Refused** with `InvalidOperationException`, before the context can run a command: a scope with another tenant,
  no tenant or a tenantless context, a transaction that has ended or that no protected context began, one of
  another service provider, and one whose setting was changed before the join. The transaction stays open for its owner.

The tenant is set once, when the transaction begins. A join sets nothing, so all contexts of one transaction work
for one tenant. Only the owner ends it. Options that you build by hand need `UseRls`; without it none of these checks run.

**Follow [the guide](../docs/row-security-second-context.md#same-tenant-adoption) before you share a
transaction.** It has the registration, the recipe, everything that is refused, and the endings that Gloaming
can't detect.

## Deploy policies: apply, then verify

Policies come from the model and not from migrations. After the tables exist, by `Migrate`, `EnsureCreated` or a
schema that you wrote yourself, make two calls:

```csharp
// The same context type, and so the same selected tables, on the connection of the migration login.
var ownerOptions = new DbContextOptionsBuilder<NotesContext>()
    .UseNpgsql(migrationConnection)
    .Options;
using var tenancy = new TenantContextAccessor();
await using var migrations = new NotesContext(ownerOptions, tenancy);
await migrations.Database.MigrateAsync(cancellationToken);
await TenantRls.ApplyAsync(migrations, cancellationToken);

// A connection of the login that the application runs with.
await using var runtime = await runtimeDataSource.OpenConnectionAsync(cancellationToken);
await TenantRls.VerifyAsync(migrations, runtime, cancellationToken);
```

**Build these options by hand, without `UseRls`.** A context from the container has the tenant interceptor,
and a deployment has no tenant, so `MigrateAsync`, `EnsureCreatedAsync` and `ApplyAsync` fail on it with
`Tenant context has not been initialized.` Setting a tenant doesn't help: in the default scope `MigrateAsync`
then fails because it has no transaction.

**Always run both.** The interceptor doesn't look at the policies. A database that was migrated without
`ApplyAsync` runs with only the EF filters, and policy-only tables with no protection at all, while the
application works as usual. Only the [verification](#verify-the-deployment) notices.

### The policies

For each selected table, `ApplyAsync` drops the policies `gloaming_tenant_exempt` and `gloaming_tenant` if they
exist, then enables and forces row security, and then creates the policies again: `gloaming_tenant` always, and
`gloaming_tenant_exempt` only for [exempt roles](#tenantless-lanes). Both names are reserved. All of it runs in
one transaction. For a text column the tenant policy is:

```sql
CREATE POLICY gloaming_tenant ON "workspace"."notes" FOR ALL TO PUBLIC
    USING ("partition" COLLATE "C" = NULLIF(current_setting('consumer.partition_key', true), ''))
    WITH CHECK ("partition" COLLATE "C" = NULLIF(current_setting('consumer.partition_key', true), ''));
```

`USING` hides other tenants' rows from reads, updates and deletes. `WITH CHECK` refuses to insert a row for
another tenant and to move a row to one. For a `uuid` column both clauses are
`"tenant_id" = NULLIF(current_setting('consumer.tenant_id', true), '')::uuid`.

- **Under this policy, a missing or empty setting hides every row and refuses every write.** On a `uuid` column,
  a tenant whose text PostgreSQL can't read as a `uuid` fails the statement that checks it, which aborts the
  transaction.
- **Text compares exactly,** also on a column with a case-insensitive collation. One setting can serve `uuid`
  and text columns, but the text policy matches one spelling of a `Guid`, and the `uuid` policy every one that
  PostgreSQL reads as the same value. Text rows under another spelling are hidden, not exposed. Admit one
  spelling for each tenant.
- **On a text column the policy can use only an index with the `C` collation.** An index with another
  collation, also the database's default, serves the EF filter and not the policy. Queries without that
  filter, such as those of policy-only tables and raw SQL, then read every tenant's rows to find their own,
  unless another condition narrows them. Give the collation to the column, for all its indexes and keys, or
  to one index:

  ```csharp
  notes.Property(row => row.Partition).UseCollation("C");
  history.HasIndex(row => row.TenantKey).UseCollation("C");
  ```

  Changing the collation of a column that already has a policy is a [retype](#later-migrations).

### Apply with `ApplyAsync`

Run it as the owner of the tables. The tables, their policy columns and the exempt roles must exist. It touches
no table that the model doesn't select, no other policy and no grant, and changes nothing for a context that
selects no tables. Running it again leaves the same policies.

- **All or nothing.** It runs in the context's current transaction, or else in one of its own. If you supply
  the transaction, commit it before you verify, because the runtime login's connection doesn't see the
  policies earlier, and roll it back when `ApplyAsync` fails or is cancelled. A transaction that Gloaming can
  tell has ended is refused with `InvalidOperationException`; it can't tell in every case, so end
  transactions through EF.
- **It locks each table exclusively** until the transaction ends. Run it at deployment and not at every start
  under load.
- **A commit of its own that is not confirmed** throws `TenantRlsCommitNotConfirmedException`, with the cause
  as its inner exception. The policies may or may not be deployed; run it again. An execution strategy that
  retries repeats a failure before the commit and never the commit. Cancelling has no effect once the commit
  has begun.
- **A cancellation before the commit** throws `OperationCanceledException` with your token. When the
  begin or the statement ended with another failure after you cancelled, that one is inside: read it
  before you run it again, because it can be an unrelated database error.
- **An ambient `System.Transactions` transaction is refused** with `InvalidOperationException` before any SQL,
  because the policies would not roll back with it.
- **A schema, table or policy column whose name is blank, contains NUL or is longer than 63 UTF-8 bytes is
  refused** with `ArgumentException` before any SQL, also by the script and the verification. PostgreSQL would
  cut a longer name, and refuses a statement that holds a NUL.
- **The timeout** is the connection string's `Command Timeout`, not EF's. EF's command logging and interceptors
  don't see the statement.

Don't select a source table of the
[committed event feed](../../Gloaming.EventSourcing/Gloaming.EventSourcing.Postgres/README.md#installation-and-write-cost):
it must have no row security.

### Apply with your own tooling

`CreateApplySql` returns the SQL that `ApplyAsync` executes, from the model and without a connection:

```csharp
string script = TenantRls.CreateApplySql(notesContext);
await File.WriteAllTextAsync("policies.sql", script, cancellationToken);
```

```bash
psql --single-transaction --set ON_ERROR_STOP=1 --file policies.sql "$MIGRATION_DATABASE"
```

- **Run it in one transaction.** It contains no `BEGIN` or `COMMIT`. Run statement by statement, a table has no
  `gloaming_tenant` policy between `DROP POLICY` and `CREATE POLICY`, and stays so if a statement in between
  fails. Its rows can be exposed for as long as row security is off, and after that where the policies that
  remain together allow access, because the script leaves other policies alone. With row security on and no such
  policies, they are hidden from everyone under row security.
- **Run it as the owner of the tables;** PostgreSQL refuses it for a login that isn't. Don't make the runtime
  login an owner for that: an owner can remove the policies, and the verification refuses it.
- **Don't call `CreateApplySql` inside a migration.** It renders the model of the code that runs it, so on
  a fresh database an old migration would name tables that don't exist yet. Put the generated text in
  `migrationBuilder.Sql`, and add a migration with a new text when the selected tables, their policy columns,
  the setting or the exempt roles change.
- **A table that the model maps without a schema** has none in the script either, and resolves in the search
  path of the session that runs it.
- **Verify afterwards** as well. The comparison is exact, so a policy that you edited fails.

### Later migrations

- **`dotnet ef migrations script` contains no policies,** unless you put the text above in a migration.
- **The model snapshot gets `Gloaming:PostgresTenantRls…` annotations** for the setting and for each selected
  table. They deploy nothing.
- **A new table has no row security until `ApplyAsync` runs,** so the data that its migration seeds is written
  without a policy.
- **A migration that changes data runs under the policies,** because forced row security covers the owner too.
  Without a tenant, its `UPDATE` and `DELETE` change no rows and still succeed, and its `INSERT` fails. Run it
  with a role that bypasses row security (superuser or `BYPASSRLS`), with an exempt migration role, or with the
  setting set for each tenant in turn.
- **PostgreSQL refuses to retype or drop a column that a policy uses.** Drop the policy first in that
  migration, and only if it exists, because on a fresh database all migrations run before the first
  `ApplyAsync`:

  ```csharp
  migrationBuilder.Sql("DROP POLICY IF EXISTS gloaming_tenant ON workspace.notes;");
  migrationBuilder.AlterColumn<string>(name: "partition", table: "notes", schema: "workspace",
      maxLength: 200, oldMaxLength: 64);
  ```

  Until `ApplyAsync` creates the policy again, only exempt roles and logins that bypass row security see the
  rows of a table that was deployed before.
- **A table that the model no longer selects keeps its policies,** because another context may select it. Remove
  them in a migration of your own. On a table that never had them, these statements change nothing:

  ```sql
  DROP POLICY IF EXISTS gloaming_tenant_exempt ON workspace.notes;
  DROP POLICY IF EXISTS gloaming_tenant ON workspace.notes;
  ALTER TABLE workspace.notes NO FORCE ROW LEVEL SECURITY;
  ALTER TABLE workspace.notes DISABLE ROW LEVEL SECURITY;
  ```

## Verify the deployment

Run the verifier after `ApplyAsync`, once for each context type that selects tables, and at startup too if the
application should refuse a database whose policies changed. It checks the **runtime login** on a connection
that you open, and uses the context only for its model:

```csharp
await using var runtime = await runtimeDataSource.OpenConnectionAsync(cancellationToken);
IReadOnlyList<TenantRlsTable> verified =
    await TenantRls.VerifyAsync(notesContext, runtime, cancellationToken);
```

**The connection** is an open one of Npgsql, not a wrapper around it, and connects as the application does:
with the same login, to the same database and with the same search path. It has no transaction, because the
verifier begins two of its own, one after the other, and rolls both back. It refuses a transaction that you
began, through Npgsql or as SQL text, and an ambient one, with `InvalidOperationException`. It leaves the
connection open, with its session as it was.

**A cancellation** throws `OperationCanceledException` with your token. When PostgreSQL reported
another failure after you cancelled, that one is inside: read it before you verify again, because it
can be an unrelated database error.

**Open the connection for this call.** The verifier checks the session as you hand it over: after a
`SET search_path` of your own, it checks the table that this path finds, and can pass while the
application uses another one.

A context that selects no tables, or that has a name or a mapping that isn't supported, is refused before the
first statement is sent.

It throws one `InvalidOperationException` that lists every violation with its table or role. Otherwise it
returns the tables that it checked, with the restrictive policies and the exempt roles of each. **Review the
restrictive policies.** They only narrow access, so they don't fail, but PostgreSQL combines them with AND: one
can hide rows from the application and from a [lane](#tenantless-lanes) that has every grant. A context that
selects no tables is refused.

**Each selected table:**

- exists, and is an ordinary table outside every partition and inheritance tree. A query that names a
  partition, or a parent or child table, applies only the policies of the table it names;
- has the policy column, with the expected type;
- has row security enabled and forced;
- has the `gloaming_tenant` policy exactly as `ApplyAsync` creates it: permissive, for all commands, to
  `PUBLIC`, with both clauses. PostgreSQL renders the deployed and the expected policy, and the two texts must
  be equal. An operator or function of another schema with the same name fails too;
- has no other permissive policy. The exception is `gloaming_tenant_exempt` where the model declares
  [exempt roles](#tenantless-lanes): permissive, for all commands, to exactly those roles, with both `USING` and
  `WITH CHECK` equal to PostgreSQL's rendering of `true`. A missing clause fails.

**The runtime login:**

- connects as itself, not switched by `SET ROLE` or `SET SESSION AUTHORIZATION`;
- sees no value in the setting, such as one from `ALTER ROLE ... SET`;
- has no `CREATE` on the schema of a selected table, of its own, through `PUBLIC` or through a role that it
  inherits.

The rest also counts what the login reaches through a membership, direct or not, even one without `INHERIT` or
`SET`:

- no `SUPERUSER` or `BYPASSRLS`, which skip the policies, no `REPLICATION`, which works outside them, and no
  `CREATEROLE`, on any version of PostgreSQL;
- not in `pg_execute_server_program`, `pg_read_server_files` or `pg_write_server_files`;
- not an exempt role of this context, nor a member of one;
- not the owner of the database, a selected table or its schema. The owner of a schema can drop its tables and
  grant itself `CREATE` again;
- no `TRUNCATE`, `REFERENCES` or `TRIGGER` on a selected table, also not through `PUBLIC`. Row security doesn't
  limit truncation, foreign key checks and triggers, so these reach other tenants' rows.

**What the verifier needs.** Without `TEMPORARY`, it throws an `InvalidOperationException` that names the
database. An error of PostgreSQL itself reaches you as Npgsql's `PostgresException`, with code `42501` for a
missing right. When the verifier fails for such a reason, the deployment is not verified:

- a writable endpoint, not a hot standby: it creates temporary tables to render the expected policies, and
  rolls them back;
- `TEMPORARY` on the database. Every role has it unless you revoked it from `PUBLIC`; then grant it to the
  runtime login. It needs no `CREATE` on a schema;
- `USAGE` on the schema of a custom collation that a policy column uses;
- `SELECT` on `pg_stat_activity`, which every role has unless it was revoked. `VerifyLaneAsync` needs it too, for
  the lane's own login;
- on a connection of a data source from `NpgsqlSlimDataSourceBuilder`, `EnableArrays()`. Without it, the
  verifier fails with `InvalidCastException`.

**What a pass doesn't tell:**

- **`CREATE` on a schema that the login could reach only by switching roles,** through a membership without
  `INHERIT`. The runtime login must not have that either, so check its memberships yourself.
- **Tables that the model doesn't select.** Test in your application that every table is either selected or
  meant to be global.
- **The grants that row security does limit** (`SELECT`, `INSERT`, `UPDATE` and `DELETE`), other logins, and
  functions and views over the tables.
- **Other sessions.** It checks the session of your connection, which a pool may have used before. By
  default Npgsql resets it first, which also removes what `UsePhysicalConnectionInitializer` set on it, so
  a new and a reused connection can give different results. With `No Reset On Close=true` the state of
  earlier code stays: a switched role or a tenant setting is refused, but a changed `search_path` can lead
  the verifier to a table of the same name in another schema. `TenantRlsTable.Table` has the schema that was
  checked. A session that began before an `ALTER ROLE ... SET` doesn't show it.
- **Another database or search path.** Use the ones that the application uses: a table without a schema in the
  model resolves in the search path of the login.
- **The [connection scope](#opt-in-connection-scope).** The verifier accepts a connection string with
  `No Reset On Close=true`, which that scope refuses.

### In the one storage verification

`AddPostgresTenantRls<TContext>` also registers these checks under `TContext`, so
[`VerifyGloamingStorageAsync<TContext>`](../../Gloaming.StorageVerification/README.md#verify-everything-that-is-registered)
makes them together with the comparison of the module's outbox, inbox and receipt tables. Pass an open connection
of the runtime login without a transaction, to the application's database and with its search path. A
[lane](#tenantless-lanes) has another login, so register it under a store key of its own with
[`AddPostgresTenantRlsLane`](../../Gloaming.StorageVerification/README.md#tenantless-lanes). Three things are particular to row security:

- **It returns only a name,** such as `tenant row security of Notes.NotesContext`. Call `VerifyAsync` to
  review the restrictive policies, the exempt roles and the schema of each table.
- **It checks the database of the connection that you pass** and doesn't compare it with the context's own. A
  pass on another database says nothing about the application's.
- **It creates the context,** in a scope of its own without a tenant, to read its model.

The call throws `InvalidOperationException`, which names the context and has the cause as its inner exception,
when the context can't be created there:

- **It needs a tenant** in its constructor, `OnConfiguring` or `OnModelCreating`. Read the tenant only in the
  member that the filter uses, such as `RequiredPartition` in the [example](#example).
- **It isn't in the service provider,** because you only build it by hand. Add it with `AddDbContext`, with the
  options that decide its model.
- **It is pooled or comes from a singleton factory,** and the provider validates scopes. Row security supports
  neither.

Until that is solved, the call fails for this store key, and so does the form without a type argument. If you
can't change the context, call `VerifyAsync`, and verify the module's tables with the methods of their storage
packages.

As `VerifyAsync` does, the call also refuses a context that selects no tables, and a schema, table or policy
column name that is blank, contains NUL or is longer than 63 UTF-8 bytes. A model that differs between
tenants, through an `IModelCacheKeyFactory`, is checked only as it is without a tenant. Call `VerifyAsync`
with a context of each tenant.

## Tenantless lanes

Maintenance, a message relay or a transfer between tenants needs rows of all tenants. A lane is a context type
and a login of its own for that work. Its access comes only from an exempt role, which the tenant context
declares for a table and `ApplyAsync` deploys as a second policy:

```csharp
accounts.HasTenantOwnership(row => row.TenantId, () => RequiredTenant)
    .HasRls(exemptRoles: ["accounts_lane"]);
```

**A session with the privileges of that role reads and writes every tenant's rows,** as far as its grants and any
restrictive policies allow. The runtime login must not be a member of it, and the verifier refuses one that is.
Gloaming installs nothing on the lane's context and checks nothing there at run time: your lane must refuse an
operation that has a tenant, and set the owner of each row that it writes.

**Follow [the guide](../docs/row-security-second-context.md#tenantless-lanes) before you deploy a lane.** Map it,
create the exempt role before `ApplyAsync` runs, review the restrictive policies, and verify both logins: the
lane's with `VerifyLaneAsync`, the tenant contexts' with `VerifyAsync`. To include the lane in the one storage
verification, register its role under the lane's own store key:

```csharp
services.AddPostgresTenantRlsLane<AccountsLane>("accounts_lane");
```

## Limits and consumer obligations

Yours to do:

- Keep two logins: one that owns and migrates the tables, and a restricted one for the runtime that meets
  [the verifier's rules](#verify-the-deployment). By no route, including a role that it could switch to, may the
  runtime login own the tables, change policies or have `CREATE` on their schemas. Deploy with the first and
  verify with the second after every migration. The runtime setup doesn't check policies or roles.
- Set the owner of each new row, and keep relationships within a tenant with keys that contain the tenant.
- Check the tables that the model doesn't select, and the permissions within a tenant.
- Give work across tenants a [lane](#tenantless-lanes) with an authorization of its own.

Not supported:

- Ambient transactions, also one enlisted with `Database.EnlistTransaction`, and adopted transactions other than
  [same-tenant adoption](#same-tenant-adoption). Both are refused.
- Pooled contexts, singleton factories, and options shared between operations.
- [Connection scope](#opt-in-connection-scope) behind a transaction or statement pooler.

Untested, so without a guarantee: other transaction interceptors that replace or change the setup, failover and
retrying execution strategies at run time, and an external transaction pooler with the default scope.

PostgreSQL itself sets two limits. It checks unique, primary and foreign keys against every row, whatever the
policies say, so a write can reveal that a hidden row with the same key exists. And it refuses `COPY FROM` into a
table with row security in effect.
