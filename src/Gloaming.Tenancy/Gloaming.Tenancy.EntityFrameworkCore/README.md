# Explicit EF tenant ownership

An opt-in EF Core Relational utility with no actor-identity, `Gloaming.Tenancy`, Access, provider,
web or hosting dependency. Its suites run on PostgreSQL, SQL Server and SQLite; the
[database support table](../../../docs/compatibility.md#database-support) states what each proves
and each database's limits. The consumer supplies
native storage keys, entities, schema, mappings, registration and saves.

## Save coordinator

This package also references [Gloaming.EntityFrameworkCore](../../Gloaming.EntityFrameworkCore/README.md).
HasTenantOwnership declares the tenant-ownership model requirement.
`AddTenantOwnershipSaveGuard<TContext>()` registers the guard and installs the save coordinator,
which runs it after all preparation. The guard reads the operation tenant from the context member the
ownership filter reads, on the saving context, so that member may be private. The save
coordinator is the guard's only save integration; it doesn't change filtering or transaction
ownership. What it doesn't cover is listed under [Not supported](#not-supported).

## Explicit model configuration

```csharp
stock.HasTenantOwnership(row => row.OrganizationKey, () => RequiredOrganizationKey);
```

The selected property must already be mapped as a direct CLR property. The required-key
expression must read a property or field of the DbContext instance, typically a private
property that resolves the consumer's selected tenant. Capturing a local key constant is
rejected. Model construction never resolves the key; cached models use each current context.

Where the model is built outside the context's own `OnModelCreating`, for example in a native
`IModelCustomizer`, pass the context being configured and read the member from it:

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

The key expression must read a property or field of its context parameter directly. The member
must be accessible to the customizer.

With either form the filter keeps no context instance: native EF reads the member from the querying
context, so every context of one type that uses a cached model reads its own tenant. Use one model
for one context type. A model given to another context type, with `UseModel` or a shared model cache
key, is unsupported: EF refuses its queries, or those of the other type that shares the model, and
this filter never reads the tenant of the context that built the model.

This call configures a non-null, consumer-populated property with `ValueGenerated.Never`,
before-save behavior `Save`, a named equality filter, ownership annotations and a native
concurrency token. It returns the native builder. Entity registration, keys, relationships and
schema stay consumer choices. The filter is named
`TenantOwnershipEntityTypeBuilderExtensions.DefaultFilterName` (`"TenantOwnership"`) unless the call
passes a `filterName`; a query leaves out only that filter with
`IgnoreQueryFilters([TenantOwnershipEntityTypeBuilderExtensions.DefaultFilterName])`.

## Save wiring

`HasTenantOwnership` declares the `tenant-ownership` capability on the model, so the context
needs its registration, which also installs the save coordinator from
[Gloaming.EntityFrameworkCore](../../Gloaming.EntityFrameworkCore/README.md):

```csharp
services.AddDbContext<InventoryDbContext>(options => options.UseNpgsql(connection));
services.AddTenantOwnershipSaveGuard<InventoryDbContext>();
```

Register it after `AddDbContext` if an interceptor of yours adds or edits owned rows. Registered
before, the guard runs first, and another tenant's row that the interceptor adds is saved unchecked.
Options you build by hand need
`UseGloamingSaveCoordinator<InventoryDbContext>(provider)` too.

The save coordinator runs the tenant guard on all four public save overloads. Where it is installed
and the registration is missing, a save fails with `Register the 'tenant-ownership' capability for
InventoryDbContext with services.AddTenantOwnershipSaveGuard.`
[Some mistakes report nothing](../../Gloaming.EntityFrameworkCore/README.md#saves-that-no-guard-checks).

Keep the operation key fixed for the DbContext lifetime. Filtering and validation read the same
member: for each tenant-owned write, the guard reads the member that entity's ownership filter
compares, on the saving context, through an accessor compiled once per member.

With automatic detection on, the save coordinator detects changes once before the guard runs.
With it off, the guard reads the states the tracker holds, as EF's save does: an undetected edit
to an `Unchanged` entry is neither checked nor written, so call `ChangeTracker.DetectChanges()`
before saving. An entry marked `Added`, `Modified` or `Deleted` without detection is still
checked, because the guard reads the owner's current value from the entity. For protected
Added rows the supplied owner must match; for Modified/Deleted rows current and original
owner must match and ownership cannot change. Comparison uses EF property equality semantics.
An unchanged owner marked modified by native detached `Update` is permitted. The guard reads each
tenant member once per save and only when protected writes exist; a null tenant fails with
`TenantOwnershipFailure.InvalidConfiguration`. Unregistered/global entries receive no implicit
ownership policy.

`TenantOwnershipException` exposes `Reason`, `EntityTypeName` and `PropertyName`, without
owner-key values. Reasons are MissingOwner=1, ForeignOwner=2, OwnershipChanged=3 and
InvalidConfiguration=4. Constructor/argument errors use native argument exceptions; consumer
key-resolution failures propagate. Membership, authorization and HTTP presentation are local.

A detached object can claim the current owner while targeting a foreign row ID. The native
ownership concurrency token supplies the stored-row predicate; zero affected rows remains
`DbUpdateConcurrencyException`. In-memory checks alone cannot protect that target. The database
evaluates that predicate with its own equality, so it refuses a foreign row only when owner
values the database treats as equal are one owner to the consumer; the proofs refuse detached
targets whose owners differ outright (see the collation limits below). Stable
ownership does not detect same-tenant competing edits; configure and advance a separate
version when the consumer needs it.

## Supported configuration and limits

The proofs cover native string and GUID keys and ordinary unshared single-table entities,
including native EF Core scalar, nested and optional complex values stored as ordinary columns
in their owner's table, and complex values/collections mapped to JSON columns. Inline and
JSON values may coexist. Inline complex leaves are checked recursively against the owner
table; JSON members inherit their container. Ownership remains a directly mapped CLR scalar
property on the entity, outside all complex values. Complex-only edits retain ordinary change
detection, ownership validation and native concurrency predicates.
Ownership conversion, inheritance, owned entity mappings, multiple entity types sharing a table,
entity splitting and view mappings are excluded. Registration and the save guard reject the
exercised unsupported configurations. A removed ownership filter, disabled tokens, generated
ownership and ignored insert ownership are rejected at the context's first save. So is a named
filter replaced by one that doesn't compare the owner with a member of the DbContext instance; if
the replacement compares another member, reads and the save guard both use that member.

A replacement written with native `HasQueryFilter` captures the context instance that builds the
model. If that model is also shared with another context type, a query from that type reads the
captured instance's tenant instead of being refused. EF caches the compiled query per model, so later
queries of the right context type can then read that tenant too.

Each ownership property is validated with its own CLR type against its own filter's member, so
one context may mix `string` and `Guid` ownership. A second registration for the same context is
ignored.

Both adapters use the same table/graph classification. A completed model is checked once, for
all its owned entity types, before save-time entry-state filtering and without resolving the
operation tenant, so a misconfigured entity fails a save that writes only others. Unsupported
owned dependents in separate tables and inheritance configured after ownership registration
therefore fail even when only an unannotated child or derived entry changes. Owned mappings
are excluded on the protected owner as well as on an explicitly selected owned entity.

| Native shape | Ownership support |
| --- | --- |
| Inline class/record values, structs and nullable record structs | Supported when their scalar leaves map to the owner table. |
| Primitive arrays/lists on the entity or inside an inline complex value | Supported as native PostgreSQL array columns; these are scalar properties, not EF complex collections. |
| Root primitive collections explicitly mapped to `jsonb` | Supported (tested with Npgsql 11.0.0). |
| Converted non-tenant scalar leaves | Supported through native EF configuration; ownership scalar converters remain excluded. |
| Optional inline values with required members or a native discriminator marker | Supported, including present values with all consumer leaves null when a marker is configured. |
| Complex collections | Supported as JSON; a separate collection table is an entity/relationship mapping. |
| JSON complex subtree below an inline complex parent | Rejected by native EF Core 11; keep JSON as a separate root value or map the containing value to JSON. |
| Owned entity graphs, inheritance, shared/split entity tables, view mappings | Deliberate unsupported ownership shapes, including native-valid variants. |

The [value-shape provider tests](../tests/Behaviour/RelationalOwnershipBehaviour.cs)
compare native and ownership-enabled DDL and exercise replacement, in-place collections,
optional transitions and foreign-write/concurrency refusal on PostgreSQL, SQL Server and SQLite.
The [graph boundary regressions](../tests/Behaviour/MappingBoundaryBehaviour.cs)
distinguish native-valid excluded mappings from supported payload shapes. Native model
validity alone does not establish a tenant predicate for every separately tracked row.

### Native relational complex value setup

```csharp
row.ComplexProperty(x => x.Text, text =>
{
    text.Property(x => x.Name).HasColumnName("Name").HasMaxLength(200);
    text.Property(x => x.TechnologyContext).HasColumnName("TechnologyContext").IsRequired(false);
});
row.HasTenantOwnership(x => x.OrganizationKey, () => RequiredOrganizationKey, "Scope");
```

Use native `ComplexProperty` configuration before or after ownership registration. No new
ownership API, serializer or save path is required. A complex value has no separate entity
identity; EF's term "table splitting" for its inline columns does not mean multiple entity
types sharing a table, which remains unsupported. Nested required/optional values use the
same mapping. An optional complex value needs a required member or native discriminator
marker so EF Core can distinguish absence from a present value; relational complex collections
are supported only as JSON. Entity navigations, keys/indexes into complex members (including
EF Core 11's indexes over JSON members) and other complex-type features beyond the shapes on
this page are outside this contract.
See Microsoft's [complex-type guide](https://learn.microsoft.com/en-us/ef/core/modeling/complex-types)
and the [EF Core 10 release notes](https://learn.microsoft.com/en-us/ef/core/what-is-new/ef-core-10.0/whatsnew),
which made complex types fully supported, including JSON mapping.

The [independent relational consumer](../tests/Fixtures/RelationalOwnership/README.md) proves
explicit column names/facets, null scalar leaves, replacement, nested-only updates, optional
transitions and mixed JSON values with automatic change detection disabled and changes detected
before each save, through both native save paths. PostgreSQL proofs verify the actual columns,
tenant guard failures and stored-owner concurrency refusal for detached nested-only
updates/deletes. Registration ordering, filter/token tampering and unsupported entity shapes have
separate model proofs.

Applications own the persisted CLR property, native mapping, schema and migrations. Replacing
a flattened projection requires a real persisted value; merely changing `Ignore` to
`ComplexProperty` may not be sufficient. Preserve existing column names/facets and inspect
migration SQL against retained data. This adapter neither changes schemas nor resets data.
Relationships, collection rows, publication immutability and tenant admission remain consumer
policy.

### Native JSON value setup and compatibility

```csharp
row.ComplexProperty(x => x.Content, content =>
{
    content.ToJson("ContentJson");
    content.ComplexCollection(x => x.Levels);
});
row.HasTenantOwnership(x => x.OrganizationKey, () => RequiredOrganizationKey, "Scope");
```

JSON values need no separate guard registration, serializer or library-owned schema.
Configure member names, enum conversion and column types through native EF/Npgsql.
The [independent consumer](../tests/Fixtures/JsonOwnership/README.md) proves multiple JSON columns,
init-only record values, collection replacement/in-place edits after reload, optional selection
transitions, root collections and explicit nullable string-enum conversion with EF 11.0.1,
Npgsql 11.0.0 and PostgreSQL 18.6. Both native save paths reject foreign JSON-only changes once
they are detected; the [JSON ownership suites](../tests/Behaviour/JsonOwnershipBehaviour.cs) also
show that, with automatic change detection disabled, an undetected one is neither checked nor
written. The optional RLS adapter accepts the same JSON shape
under its ownership mappings (unconverted `string` on `text` or `varchar`, or unconverted
`Guid` on `uuid`) and deployed policy requirements; its RLS JSON proof uses `string`
ownership.

Native EF Core 11 limitations still apply. Complex collection declarations
must implement `IList<T>` (the proof uses `List<T>`); `IReadOnlyList<T>` declarations are
rejected. Constructors cannot
bind complex-member/collection parameters: positional records containing them need an
EF-compatible constructor, such as a private parameterless constructor, or separate persistence
value types. Scalar-only leaf records are exercised without that extra constructor. Initialize
collection properties empty for materialization and seed defaults explicitly when creating a
new entity; EF can populate an existing collection during reload. Passing the ownership model
check does not certify arbitrary CLR shapes, custom serialization, nullability or EF features.

Applications own adoption of typed JSON into existing columns. Preserve JSON member/enum
representation intentionally and review native migration SQL against retained data; this library
does not convert payloads or run migrations. Immutable revisions, snapshots, source locks and
within-tenant rules remain module policy. Native MAF/Gloaming checkpoint and history JSON is
opaque library-owned text and is outside this typed business-value mapping capability.

The Sales consumer additionally proves an independently mapped child with explicit ownership
registration and a native tenant-bearing foreign key to its parent's alternate key. A
relationship does not automatically protect or register the child. Consumers configure
principal/foreign keys and deletion policy themselves; row validation alone does not prove
that a referenced parent has the same owner.

When ownership participates in a native EF key, key immutability can reject a change during
change detection before a typed ownership failure is produced. The utility does not translate
native key/relationship failures. Same-owner detached customer edits are proven with the
Sales alternate key.

Consumers keep the supported model intact. Validation is a save-time check, not a query
interceptor; an altered/bypassed filter cannot be assumed to protect reads. Changing/removing
ownership annotations deliberately is outside supported wiring. Unregistered entities are
not inferred from names; consumer model tests classify all expected tables.

`IgnoreQueryFilters`, foreign tracked entities/identity-map lookups,
privileged maintenance and arbitrary same-process code remain consumer responsibilities.
The proofs compare owners under each database's default collation. PostgreSQL and SQLite compare
text exactly. SQL Server's default collation ignores case and its `=` ignores trailing spaces, so
there a text owner's read filter, which the database evaluates, matches owners that differ only
in case or trailing spaces. The SQL Server suite proves that an edit to a row loaded through
that filter is refused, because the save guard compares the tracked owners exactly; the
PostgreSQL and SQLite suites prove the filter hides that row
([database support](../../../docs/compatibility.md#database-support)). The detached stored-row
predicate also uses the database's equality, and no proof covers a detached write whose owner
differs from the stored one only in case or trailing spaces. Use a case-sensitive
collation on text owner columns and reject or normalize trailing spaces on SQL Server.
Custom collations, key comparers
and storage strategies need their own proofs of consistent identity semantics. The library
neither opens transactions, saves, commits nor retries. Registration is explicit: register the guard
with the save coordinator as above. Native
saves/transactions remain visible; no ambient scope or base DbContext is introduced.

See the [ownership consumer](../samples/PersistenceDemo/README.md) for executable usage.

## Not supported

- Automatic ownership stamping. The guard rejects absent, foreign or changed ownership and never
  fills or corrects it.
- Tenant transfer: no operation moves a row to another owner.
- Raw SQL, bulk writes and direct ADO.NET commands, which bypass the save guard,
  including [PostgreSQL outbox and inbox storage](../../Gloaming.Messaging/Gloaming.Messaging.Postgres/README.md#tenancy-and-row-security).
  Restrict access to those tables with database grants and row-level security.
- The excluded mapping shapes listed under
  [supported configuration and limits](#supported-configuration-and-limits).
- Providers other than PostgreSQL, SQL Server and SQLite are unproven.

## Optional PostgreSQL row security

The separate [PostgreSQL adapter](../Gloaming.Tenancy.EntityFrameworkCore.Postgres/README.md)
adds `.HasTenantOwnership(...).HasRls()`, under one `HasRlsSetting(settingName)` per context,
for unconverted `string` ownership on `text`
or `varchar` and `Guid` ownership on `uuid`, policy-only tables, read/write policy
deployment from the model, a deployed-policy verifier and tenantless lanes.
Its registration installs a native interceptor that sets the tenant transaction-locally by
default, with opt-in connection scope, and lets a selected context adopt another one's transaction
for the same setting and tenant. Transactions remain caller-owned. This base
ownership package stays independent of `Gloaming.Tenancy` and Npgsql; providers read its model metadata
through the public extensions below.

## Provider integration

A provider package, such as the PostgreSQL row-security adapter, reads declared ownership from
the EF model through two public extensions on `IReadOnlyEntityType`. It needs no internal
access to this package.

```csharp
foreach (IReadOnlyEntityType entity in model.GetEntityTypes())
{
    IReadOnlyProperty? owner = entity.FindTenantOwnershipProperty();
    if (owner is not null && !entity.SupportsTenantOwnership())
        throw new InvalidOperationException("Unsupported ownership mapping.");
}
```

- `FindTenantOwnershipProperty()` returns the property that `HasTenantOwnership` selected, or
  `null` when the entity declares no ownership. Its CLR type is the ownership key type; read
  its column with native `GetColumnName(StoreObjectIdentifier)`.
- `SupportsTenantOwnership()` reports whether the mapping is a shape ownership supports: an
  ordinary, unshared single-table entity, with the exclusions listed under
  [supported configuration and limits](#supported-configuration-and-limits). It needs no
  declaration, so a provider can apply the same rule to tables it protects without ownership.
  `HasTenantOwnership` and the save guard apply the same rule. Check the completed model:
  configuration after the declaration can change the result.

The ownership filter name is an internal annotation, not provider metadata. A provider builds
its own predicate from the property and its own tenant setting.

RLS does not enforce within-tenant permissions or contain a credential holder who can forge the
custom tenant setting.

PostgreSQL tenant setup belongs to the
[RLS adapter](../Gloaming.Tenancy.EntityFrameworkCore.Postgres/README.md)'s interceptor.
The base ownership package generates no policies and binds no tenant context; provider-specific
setup belongs to the selected optional package. The save coordinator retains its own
dependencies and does not perform transaction setup.
