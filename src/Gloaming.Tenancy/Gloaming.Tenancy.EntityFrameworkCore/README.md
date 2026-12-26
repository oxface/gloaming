# Gloaming.Tenancy.EntityFrameworkCore

Keeps the rows of tenants apart in EF Core, for the entities that you declare: one declaration adds a query
filter on the owner, and a save guard refuses a write whose owner, as the context tracks it, is another tenant.

## When to use it

- Tenants share tables, and each tenant-owned row has a column with the key of its owner.
- You write rows through `SaveChanges`, and want a missing or foreign owner to fail the save.

It is a check in your process, not a boundary of the database:
[SQL and bulk writes bypass it](#what-it-doesnt-protect). It keeps two tenants apart only while the filter is on,
and only where the database's own `=` tells their keys apart, which
[SQL Server's doesn't always](#text-owners-on-sql-server). On PostgreSQL,
[`Gloaming.Tenancy.EntityFrameworkCore.Postgres`](../Gloaming.Tenancy.EntityFrameworkCore.Postgres/README.md)
adds row security, which the database applies to the reads and writes of a restricted login on the tables that you
select, raw SQL included.

## Install

```bash
dotnet add package Gloaming.Tenancy.EntityFrameworkCore
```

It brings EF Core Relational and the save coordinator of
[`Gloaming.EntityFrameworkCore`](../../Gloaming.EntityFrameworkCore/README.md), and no database provider. It
doesn't need `Gloaming.Tenancy`: your context supplies the tenant's key from wherever it gets it. It is
tested on PostgreSQL, SQL Server and SQLite;
[database support](../../../docs/compatibility.md#database-support) has the limits of each.

## Example

```csharp
public sealed class InventoryDbContext(
    DbContextOptions<InventoryDbContext> options, ITenantContextAccessor tenants) : DbContext(options)
{
    internal string RequiredOrganizationKey => tenants.Current.RequireTenant().Value;

    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
        modelBuilder.Entity<StockRow>()
            .HasTenantOwnership(row => row.OrganizationKey, () => RequiredOrganizationKey);
}

services.AddDbContext<InventoryDbContext>(options => options.UseNpgsql(connection));
services.AddTenantOwnershipSaveGuard<InventoryDbContext>();
```

`ITenantContextAccessor` comes from [`Gloaming.Tenancy`](../Gloaming.Tenancy/README.md).

## Guides

- [Declare the owner](#declare-the-owner) and [what a save checks](#what-a-save-checks).
- [Supported mappings](#supported-mappings), with
  [complex values in columns](#complex-values-in-columns) and
  [complex values in JSON](#complex-values-in-json).
- [What it doesn't protect](#what-it-doesnt-protect), and
  [text owners on SQL Server](#text-owners-on-sql-server).
- [PersistenceDemo](../samples/PersistenceDemo/README.md): a program with two contexts and two tenants.

## Declare the owner

`HasTenantOwnership(owner, requiredTenant)` takes two expressions:

- **The owner** is a CLR property that the entity already maps directly, such as a `string` or a `Guid`. A
  value converter on it is refused. One context can mix owners of different types.
- **The required tenant** reads a property or field of the context instance, which may be private. A
  captured local value is refused. Building the model doesn't read the member; each query and each save
  reads it from the context that runs it. Keep its value the same for the lifetime of the context.

The call makes the owner required, saved as you set it and never generated, makes it a concurrency token,
and adds a query filter that compares it with the member. Your application sets the owner of each new
row. Keys, relationships and the schema stay yours.

The filter is named `TenantOwnershipEntityTypeBuilderExtensions.DefaultFilterName` (`"TenantOwnership"`)
unless you pass a `filterName`. A query leaves out only that filter with
`IgnoreQueryFilters([TenantOwnershipEntityTypeBuilderExtensions.DefaultFilterName])`.

**Each owned entity needs its own declaration.** A relationship to an owned row doesn't protect the other
row, and the guard doesn't check that a referenced row has the same owner. Put the owner in the foreign
key for that, as [Sales in the Wholesale sample](../../../samples/Wholesale/modules/Sales/Sales/SalesDbContext.cs) does.
An entity without a declaration is global, and nothing warns about one that you forgot: test the list of
your owned entities.

### Outside `OnModelCreating`

Where the model is built elsewhere, for example in an `IModelCustomizer`, pass the context that is being
configured and read the member from it. The member must be accessible to that code:

```csharp
public override void Customize(ModelBuilder modelBuilder, DbContext context)
{
    base.Customize(modelBuilder, context);
    modelBuilder.Entity<StockRow>().HasTenantOwnership(
        row => row.OrganizationKey,
        (InventoryDbContext)context,
        inventory => inventory.RequiredOrganizationKey);
}
```

### One model for one context type

EF caches a model, and every context of one type that uses it reads its own tenant. Don't give the model
to another context type, through `UseModel` or a shared model cache key. EF then refuses the queries of
that type, or those of the type that shares the model with it. The filter that this package adds never
reads the tenant of the context that built the model.

**A filter that you write yourself can.** If you replace the ownership filter with `HasQueryFilter`, your
filter holds the context instance that built the model. A query from another context type that shares the
model then reads that instance's tenant instead of being refused. EF caches the compiled query for each
model, so later queries of the right context type can read that tenant too.

## What a save checks

`AddTenantOwnershipSaveGuard<TContext>()` registers the guard and installs the save coordinator that runs
it, on the sync and async saves of the contexts that EF's dependency injection builds. A second
registration for a context is ignored.

- **Register it after `AddDbContext`** if an interceptor of yours adds or edits owned rows. Registered
  before, the guard runs first, and another tenant's row that the interceptor adds is saved unchecked.
- **A missing registration fails a save only where the save coordinator is installed.** Elsewhere, such as
  with options that you build by hand, the save succeeds unchecked. See
  [saves that no guard checks](../../Gloaming.EntityFrameworkCore/README.md#saves-that-no-guard-checks) and
  [options that you build yourself](../../Gloaming.EntityFrameworkCore/README.md#options-that-you-build-yourself).

Before the save writes anything, the guard checks the model and then every added, modified or deleted row
of an owned entity. It reads the required tenant only when there is such a row, once for each member. A
broken rule throws `TenantOwnershipException`:

| `Reason` | When |
| --- | --- |
| `MissingOwner` (1) | The row has no owner. The guard doesn't fill it in |
| `ForeignOwner` (2) | The owner isn't the required tenant |
| `OwnershipChanged` (3) | The current owner of an existing row differs from its original one |
| `InvalidConfiguration` (4) | The [mapping](#supported-mappings) is unsupported, the filter or another part of the declaration was changed, the required tenant is null, or the saving context doesn't have the member that the filter reads |

The exception names the entity and the property and never an owner's key. An exception that your own member
throws, such as `TenantRequiredException`, propagates unchanged. After you correct the rows, the same
context can save again.

**The whole model is checked,** so a wrong mapping of one entity fails a save that writes only others.
Changed declarations are a removed filter, a disabled concurrency token, a generated owner and an owner
that inserts ignore. A filter of the same name that you wrote is accepted if it compares the owner with a
member of the context; reads and the guard then both use that member.

**Change detection** follows [the save
coordinator](../../Gloaming.EntityFrameworkCore/README.md#change-detection). With automatic detection off, an
edit to an `Unchanged` entry that you didn't detect is neither checked nor written. An entry that is already
`Added`, `Modified` or `Deleted` is checked with its current owner all the same.

**A row that was not loaded** can claim the current tenant and have the ID of another tenant's row. The guard
can't see that, but the concurrency token can: the owner is in the `WHERE` of the update or delete. Where the
database's `=` tells the two owners apart, no row matches, and EF throws `DbUpdateConcurrencyException`; on
[SQL Server](#text-owners-on-sql-server) a text owner can match all the same. The owner detects no competing
edits within a tenant. For those, add a version of your own.

**An owner that is part of a key** can fail earlier: EF refuses to change a key value during change
detection, with its own exception.

## Supported mappings

An owned entity is an ordinary entity with a table of its own. Views, inheritance (TPH, TPT and TPC), owned
entity types on either side, two entity types in one table and an entity split over several tables are
refused, also where EF accepts them, because each separately tracked row needs its own owner. The
declaration checks this for the mapping so far, and the guard for the finished model.

Complex values belong to the row of their entity and need no declaration. Configure them before or after the
owner, which stays a property of the entity itself:

| Mapping | Supported |
| --- | --- |
| Complex classes, records, structs and nullable structs in columns | Yes, where every scalar member has a column in the entity's table |
| An optional complex value in columns | Yes, with a required member or a discriminator, by which EF tells an absent value from a present one |
| Arrays and lists of primitive values, on the entity or in a complex value | Yes, as EF maps them: array columns on PostgreSQL, JSON text on SQL Server and SQLite. On the entity also as `jsonb` |
| Value converters on other properties than the owner | Yes |
| Complex values and collections in JSON columns, also beside complex values in columns | Yes |
| A complex collection in columns | No. Map it to JSON, or make it an entity with an owner |
| A JSON value inside a complex value in columns | No: EF Core 11 refuses it. Map it on the entity, or the whole value to JSON |

The supported shapes are tested. Other features of complex types are not, such as indexes over their
members.

### Complex values in columns

```csharp
row.ComplexProperty(x => x.Text, text =>
{
    text.Property(x => x.Name).HasColumnName("Name").HasMaxLength(200);
    text.Property(x => x.TechnologyContext).HasColumnName("TechnologyContext").IsRequired(false);
});
row.HasTenantOwnership(x => x.OrganizationKey, () => RequiredOrganizationKey);
```

A change to only a nested value is checked like any other change of the row. If you turn existing columns
into a complex value, keep their names, lengths and nullability, and read the generated migration before you
run it on stored data. Microsoft describes complex types in its
[guide](https://learn.microsoft.com/en-us/ef/core/modeling/complex-types).

### Complex values in JSON

```csharp
row.ComplexProperty(x => x.Content, content =>
{
    content.ToJson("ContentJson");
    content.ComplexCollection(x => x.Levels);
});
row.HasTenantOwnership(x => x.OrganizationKey, () => RequiredOrganizationKey);
```

EF Core 11 sets these limits:

- Declare a complex collection as a type that implements `IList<T>`, such as `List<T>`. `IReadOnlyList<T>` is
  refused.
- EF can't pass a complex value or collection to a constructor. A positional record that contains one needs
  another constructor that EF can use, such as a private one without parameters. A record of only scalar
  values doesn't.
- EF can add to a collection that already exists when it loads a row. Initialize the property empty, and set
  your defaults where you create the entity.

Changing the names or the enum format inside a JSON value is a change of stored data, and this package
converts none. Read the generated migration before you run it on stored data.

## What it doesn't protect

- **Writes that skip `SaveChanges`:** `ExecuteUpdate`, `ExecuteDelete`, SQL, bulk writes and ADO.NET
  commands, among them
  [the PostgreSQL outbox and inbox](../../Gloaming.Messaging/Gloaming.Messaging.Postgres/README.md#tenancy-and-row-security).
  Restrict them with the rights of the login and with row security.
- **Reads without the filter:** `IgnoreQueryFilters`, SQL that EF doesn't compose, and rows that the context
  already tracks, which `Find` returns without a query.
- **Reads under a changed model.** The guard checks the declaration when the context saves, and nothing
  checks it for a query.
- **Work within a tenant.** Membership, permissions and rules between a tenant's own rows are yours.

It begins, commits and retries nothing.

### Text owners on SQL Server

PostgreSQL and SQLite compare text exactly by default. SQL Server's default collation ignores case, and its
`=` ignores trailing spaces under every collation. So for a `string` owner there:

- **The filter returns rows of an owner that differs only in case or trailing spaces.** The guard compares
  exactly and refuses to save a change to such a loaded row.
- **A row that was not loaded** is protected only by the database's `=`. An update or delete that claims the
  current tenant is not refused when the stored owner differs only that way. No test covers this case.

Use a case-sensitive collation on the owner column, and refuse or trim trailing spaces before you store an
owner. Only the default collations are tested; test custom collations and value comparers yourself.

## Not supported

- Filling in or correcting an owner.
- Moving a row to another tenant.
- Databases other than PostgreSQL, SQL Server and SQLite are untested.

## For provider packages

A package that protects the same tables in the database, such as the PostgreSQL package, reads the
declaration from the EF model through two extensions of `IReadOnlyEntityType`:

```csharp
foreach (IReadOnlyEntityType entity in model.GetEntityTypes())
{
    IReadOnlyProperty? owner = entity.FindTenantOwnershipProperty();
    if (owner is not null && !entity.SupportsTenantOwnership())
        throw new InvalidOperationException("Unsupported ownership mapping.");
}
```

- `FindTenantOwnershipProperty()` returns the owner's property, or null when the entity declares none. Its CLR
  type is the type of the key. Read its column with `GetColumnName(StoreObjectIdentifier)`.
- `SupportsTenantOwnership()` tells whether the entity has one of the [supported
  mappings](#supported-mappings), with or without a declaration, so that a provider can hold tables without an
  owner to the same rule. Call it on the finished model, because configuration after the declaration can
  change the result.

The name of the ownership filter is internal. Build a predicate of your own from the property.
