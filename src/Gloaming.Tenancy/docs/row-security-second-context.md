# Row security with a second context

Two ways to use a second EF context beside the one that
[`Gloaming.Tenancy.EntityFrameworkCore.Postgres`](../Gloaming.Tenancy.EntityFrameworkCore.Postgres/README.md)
protects:

- [Same-tenant adoption](#same-tenant-adoption): a second context writes for the same tenant, in the same
  transaction.
- [Tenantless lanes](#tenantless-lanes): a second context works on the rows of all tenants, with a login of
  its own.

The package's README has the setup, the policies and the verification that both build on. Follow this guide before
two contexts share a transaction, and before you deploy a lane.

## Same-tenant adoption

Use it for a module with a second context of its own, such as a journal beside its notes, whose rows must
commit together with the rows of the first. The owning context begins the transaction as usual, and the
adopting context joins it with EF's `UseTransaction`.

Contexts of two modules pass the same checks, but one transaction then couples the modules, and Gloaming
doesn't recommend that for most cases
([data ownership](../../../modular-monolith-patterns/references/data-ownership.md#no-transaction-across-modules)).
Let each module commit its own change, and connect them with [messages](../../Gloaming.Messaging/README.md) or
a [workflow](../../Gloaming.Messaging/docs/workflows.md).

Register the adopting type at startup, beside the usual registration of the owning type:

```csharp
services.AddPostgresTenantRls<JournalContext>();
services.AddTenantOwnershipSaveGuard<JournalContext>();
```

In the operation, `provider` is its scoped service provider:

```csharp
await using var transaction = await notes.Database.BeginTransactionAsync(cancellationToken);
notes.Notes.Add(decision);
await notes.SaveChangesAsync(cancellationToken);

// Options on the owner's connection, then UseRls with the same operation's provider.
var options = new DbContextOptionsBuilder<JournalContext>()
    .UseNpgsql(notes.Database.GetDbConnection())
    .UseRls<JournalContext>(provider);
await using var journal = new JournalContext(options.Options, tenancy);
await journal.Database.UseTransactionAsync(transaction.GetDbTransaction(), cancellationToken);

journal.Entries.Add(entry);
await journal.SaveChangesAsync(cancellationToken);
await transaction.CommitAsync(cancellationToken); // Both writes commit or roll back together.
```

**Always call `UseRls`.** Options with only `UseNpgsql(connection)` have neither the adoption check nor the
check of each command, and are not supported.

### Join from another scope

One transaction can hold several units of work that each have an operation scope of their own, such as the messages
of a batch. A context of each scope joins the owner's transaction in turn. Set the tenant in the new scope before
the join, after your own admission. Then put the scope's registered context on the owner's connection:

```csharp
await using var scope = scopes.CreateAsyncScope();
scope.ServiceProvider.GetRequiredService<ITenantContextInitializer>()
    .Initialize(TenantContext.ForTenant(tenant));
var unit = scope.ServiceProvider.GetRequiredService<NotesContext>();
unit.Database.SetDbConnection(notes.Database.GetDbConnection());
await unit.Database.UseTransactionAsync(transaction.GetDbTransaction(), cancellationToken);
```

The join compares the tenant of the new scope with the tenant that the transaction began with, and refuses
another one. It never changes the setting, so all units of one transaction work for one tenant. Disposing the
scope leaves the connection and the transaction to their owner.

### What is accepted

Gloaming records each transaction that a protected context begins, once for the application's service provider.
`UseTransaction` on a protected context accepts only such a transaction, from any scope of that provider, while
the context that began it still has it open, for the same setting name and tenant. It then reads the setting on
the transaction, and the value must still equal the tenant exactly. These are refused with
`InvalidOperationException`, and the transaction is left as it was:

- a transaction of another tenant than the joining context's scope, and any transaction when that scope has no
  tenant or is tenantless;
- a transaction whose setting was cleared, or set to another tenant;
- a context with another setting name;
- a transaction that you or an unprotected context began, or that a context of another service provider began,
  such as another host in the same process;
- one that you began yourself on a connection from
  [connection scope](../Gloaming.Tenancy.EntityFrameworkCore.Postgres/README.md#opt-in-connection-scope). It
  carries the tenant, but Gloaming didn't see it begin;
- one that was committed, rolled back or disposed, or whose commit or rollback failed;
- an ambient transaction.

A check that is refused, fails or is cancelled records nothing, so the context has not joined, and it never ends
the transaction. Cancelling while the check runs on the server aborts the transaction, as with any cancelled
statement, so the owner can only roll it back. When PostgreSQL reports another failure of the check
after you cancelled, `UseTransactionAsync` throws `OperationCanceledException` with your token. The
original is inside: read it before you try again, because it can be an unrelated database error.

### Only the owner ends it

- **The adopting context's commit and rollback are refused** before any SQL, whatever transaction ID you passed
  to `UseTransaction`. The transaction stays open for its owner.
- **Disposing the adopted EF transaction doesn't end the database transaction,** because EF doesn't own it.
- **After the owner's transaction ends through the owner's context,** the adopting context's commands, saves and
  savepoints are refused before any SQL, even when Npgsql reuses the same transaction object for a newer
  transaction.
- **Savepoints** that the adopting context makes keep the tenant when it rolls back to them.

### Limits of adoption

- **Commit, roll back and dispose only through the owner.** Gloaming refuses the adopting context's commit and
  rollback and nothing else. Ending the transaction on the ADO.NET object, with SQL text, or through a context
  without `UseRls` or without a selected table is not detected, and is not supported.
- **A context that selects no table is not checked at all.** When it joins the owner's transaction, its SQL,
  savepoints, commit and rollback run there unchecked.
- **All contexts work for one tenant,** also when each has a scope of its own. There is no count of participants and
  no coordinated commit.
- **Don't change the setting in a unit of work.** Gloaming reads it when a context joins. A change after that is not
  detected, and it applies to the owner and to every context that has joined, until the transaction ends or rolls back
  to an earlier savepoint.
- **One context at a time uses the connection.** Neither EF nor Npgsql supports commands of two contexts on it at the
  same time. Await a unit's work before the next one joins and before the owner ends the transaction.
- **Connection scope doesn't extend to the adopting context,** which gets the connection open. If EF later reopens
  the connection for it, after the owner closed it, that is an ordinary open, and the adopted transaction is gone.
- **One connection to one database.** Adoption across connections isn't supported.

## Tenantless lanes

Some work crosses tenants on purpose: maintenance, a message relay, a transfer. A lane gives it a context type
and a login of its own. Its only access to the rows is a deployed policy that names an exempt role.

### Declare the exempt role

Declare it on the tenant context, which keeps the ownership, the migrations and the policies:

```csharp
modelBuilder.HasRlsSetting("consumer.tenant_id");
accounts.HasTenantOwnership(row => row.TenantId, () => RequiredTenant)
    .HasRls(exemptRoles: ["accounts_lane"]);
```

`HasRlsPolicy` takes the same `exemptRoles`. They are PostgreSQL role names in lowercase that need no quotes, each
listed once. `public`, `none` and `pg_` roles are refused, because PostgreSQL reads even a quoted `"public"` in a
policy as every role.
[`ApplyAsync`](../Gloaming.Tenancy.EntityFrameworkCore.Postgres/README.md#deploy-policies-apply-then-verify) then
creates a second policy beside `gloaming_tenant`. The roles must exist when it runs:

```sql
CREATE POLICY gloaming_tenant_exempt ON "workspace"."accounts" FOR ALL TO "accounts_lane"
    USING (true) WITH CHECK (true);
```

PostgreSQL combines the two with OR. **A session with the privileges of the exempt role reads and writes every
row,** as far as its grants and any restrictive policies allow. Another session under row security gets no more
than `gloaming_tenant` admits, as long as the table has no other permissive policy. When you remove a table's last
exempt role from the model, the next `ApplyAsync` drops the policy.

**A restrictive policy of your own can limit the lane too.** Where it applies to the lane's role and command,
PostgreSQL combines it with these by AND, so it can hide rows from the lane, and neither verification fails for it.
Review `TenantRlsTable.RestrictivePolicies`, which `VerifyAsync` returns, before you rely on a lane.

### Map the lane

Map a separate context type to the same tables, without ownership and without row security, and exclude the tables
from its migrations. It is an ordinary context on the lane's connection string. Gloaming installs nothing on it, and
it sets no tenant.

A lane can read every tenant's rows, so let its constructor refuse an operation that has a tenant. It runs when the
container builds the context, so initialize the tenant context first:

```csharp
internal sealed class AccountsLane : DbContext
{
    public AccountsLane(DbContextOptions<AccountsLane> options, ITenantContextAccessor tenancy)
        : base(options)
    {
        if (tenancy.Current.Tenant is not null) // Current also throws when uninitialized.
            throw new InvalidOperationException("AccountsLane requires TenantContext.Tenantless().");
    }

    public DbSet<Account> Accounts => Set<Account>();

    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
        modelBuilder.Entity<Account>()
            .ToTable("accounts", "workspace", table => table.ExcludeFromMigrations());
}

services.AddDbContext<AccountsLane>(options => options.UseNpgsql(laneConnection));
```

```csharp
tenancy.Initialize(TenantContext.Tenantless());
var lane = provider.GetRequiredService<AccountsLane>(); // Its constructor checks the context.
var all = await lane.Accounts.ToListAsync(cancellationToken); // Every tenant's rows, unless a restrictive policy hides some.
```

Keep `HasTenantOwnership`, `HasRls` and `HasRlsPolicy` out of the lane's model, and don't call
`AddPostgresTenantRls` or `UseRls` for it. Gloaming doesn't check that. The tenant contexts stay as they are: in a
tenantless operation they still fail.

### Create the login

Create the exempt role before `ApplyAsync` runs. Give the login that role with `INHERIT`, and the grants to the
role:

```sql
CREATE ROLE accounts_lane NOLOGIN;
GRANT USAGE ON SCHEMA workspace TO accounts_lane;
GRANT SELECT, INSERT, UPDATE, DELETE ON workspace.accounts TO accounts_lane;
CREATE ROLE accounts_lane_login LOGIN PASSWORD '...' INHERIT;
GRANT accounts_lane TO accounts_lane_login;
```

### Verify both logins

At deployment or startup, open a connection with the connection string that the lane uses and verify the lane's
login on it, beside
[`VerifyAsync`](../Gloaming.Tenancy.EntityFrameworkCore.Postgres/README.md#verify-the-deployment) for the tenant
context:

```csharp
await using var connection = new NpgsqlConnection(laneConnection);
await connection.OpenAsync(cancellationToken);
await TenantRls.VerifyLaneAsync(connection, "accounts_lane", cancellationToken);
```

**`VerifyLaneAsync`** refuses an unsupported role name with `ArgumentException` before it uses the connection. As
`VerifyAsync` does, it takes an open connection of Npgsql's own, refuses a current or ambient transaction with
`InvalidOperationException`, and leaves the connection open. It then reports every violation in one
`InvalidOperationException`:

- the session runs as another role than the one it connected as. Grant the exempt role to the login instead of
  switching to it;
- the login is a superuser or has `BYPASSRLS`. Both skip row security on every table, so the policy would not limit
  the lane;
- the exempt role doesn't exist;
- the login doesn't hold the role's privileges, because it was granted the role without `INHERIT` or not at all.

`AddPostgresTenantRlsLane<AccountsLane>("accounts_lane")` records the same checks for the
[one storage verification](../../Gloaming.StorageVerification/README.md#tenantless-lanes), under the lane's own
store key. `VerifyGloamingStorageAsync<AccountsLane>(connection)` then makes them on a connection of the lane's
login, together with the comparison of the tables that you registered under that key. It installs nothing on the
lane's context.

The lane's login needs `SELECT` on `pg_stat_activity`, as the runtime login does for `VerifyAsync`. Every role has
it unless it was revoked. Without it the call ends with Npgsql's `PostgresException`, code `42501`, before it
reports any violation.

**`VerifyAsync`**, with the runtime login of the tenant contexts, checks the roles that this context's model
declares. It returns each table's exempt roles in `TenantRlsTable.ExemptRoles`, and fails when:

- a declared exempt policy is missing, or isn't a permissive policy for all commands to exactly the declared roles;
- its `USING` or its `WITH CHECK` differs from PostgreSQL's rendering of `true`, or is missing;
- a table has a permissive `gloaming_tenant_exempt` policy and the model declares no exempt role for it;
- the runtime login is an exempt role or a member of one, directly or not, even without `INHERIT` or `SET`.

So a tenant context that is configured with the lane's login by mistake fails here. Nothing else detects that
mistake, under which the context's queries would no longer be limited to one tenant by the database.

### Limits of lanes

- **Nothing checks the lane's login at run time,** so verify again after you change it. A login
  without the role gets PostgreSQL's permission errors, or, if it has grants of its own, reads no
  rows and has its inserts refused. An outbox relay then claims nothing on every call. A login that
  became a superuser or got `BYPASSRLS` skips row security on every table.
- **`VerifyLaneAsync` checks one session.** A `SET ROLE` that the lane's code sends later is not detected.
- **Lane code is privileged.** Nothing checks the owner of a row that it writes, so it must set the owner itself. It is
  the only place where a row can move to another tenant.
- **Source tables of the committed event feed** stay without row security; a lane doesn't change that.
