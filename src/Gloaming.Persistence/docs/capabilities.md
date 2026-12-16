# Persistence composition and capabilities

This family guide and package-local contracts describe supported ownership mappings, save integration and optional RLS.

## Supported composition

HasTenantOwnership configures a consumer-populated ownership property and context-bound equality
filter. Its save guard, registered with AddTenantOwnershipValidation and run by the save
coordinator, compares tracked entries' owners in memory with EF property equality (exact for
text) and rejects missing/foreign
ownership and changes to ownership before protected saves. A detached object that targets a
foreign stored row is rejected separately, by the native ownership concurrency predicate, which
the database evaluates with its own text equality. That predicate refuses the write only when
owner values the database treats as equal are one owner to the consumer. SQL Server's default
collation treats owners differing only in case or trailing spaces as equal; the suites prove
that for the read filter, where save validation then refuses an edit to the loaded row, not for
a detached write (see the [SQL Server limits](../../../docs/compatibility.md#database-support)).
The supported configuration
covers ordinary unshared single-table entities with native
string/GUID ownership keys, including native EF scalar, nested and optional complex values in
ordinary owner-table columns, alongside JSON complex values/collections; PostgreSQL, SQL Server
and SQLite are the verified providers ([database support](../../../docs/compatibility.md#database-support)).
Complex-only changes retain ordinary root ownership validation and concurrency.
The payload proofs also include record structs, nullable structs, primitive arrays/lists,
root primitive JSON collections, optional discriminator markers and converted non-tenant leaves.
Completed-model shape validation rejects excluded owned/inherited graphs before changed-entry
selection, including child-only writes. Both adapters share that classification.
See [relational setup and proof](../Gloaming.Persistence.EntityFrameworkCore/README.md#native-relational-complex-value-setup)
and [JSON compatibility](../Gloaming.Persistence.EntityFrameworkCore/README.md#native-json-value-setup-and-compatibility).

Select only the packages needed by the consumer:

- [Gloaming.Persistence.EntityFrameworkCore](../Gloaming.Persistence.EntityFrameworkCore/README.md)
- [Gloaming.Persistence.EntityFrameworkCore.Postgres](../Gloaming.Persistence.EntityFrameworkCore.Postgres/README.md):
  one `HasRlsSetting(settingName)` per context, explicit `.WithRls()` and policy-only
  `WithRlsPolicy` selection, read/write
  policies applied from the model with a deployed-policy verifier,
  automatic admitted-tenant context using native EF interceptors (transaction-local by default,
  with opt-in connection scope and same-tenant adoption) and tenantless lanes with exempt-role
  policies.

## Consumer obligations

Consumers populate ownership, establish a fixed operation key, map entities and relationships, own
migrations and register the ownership capability with the save coordinator, which covers both
sync/async saves. They choose tenant admission,
same-tenant foreign keys, separate edit-version tokens and final transactions/save/commit. The provider-independent
ownership package requires no Tenancy or ActorIdentity dependency. The optional PostgreSQL
adapter reads Tenancy core through the host-provided immutable accessor; admission and
within-tenant permissions remain consumer policy.

Package selection, wiring and deferred features follow the
[rules shared by every family](../../../docs/design.md#dependencies-and-optional-execution).

The [Wholesale Sales HTTP composition](../../../samples/Wholesale/Api/README.md#restricted-logins-and-sales-row-security)
exercises the PostgreSQL capability against eight finite tables, including accepted profile
audit and command receipts. The RLS adapter supports unconverted `string` ownership on
PostgreSQL `text`/`varchar` and unconverted `Guid` ownership on `uuid`; blank-padded character
keys remain rejected.
Ownership validation uses one key type per context, so a context can't mix `string` and `Guid`
ownership; a `uuid`-owned context can still protect text tables, such as audit history, with
policy-only selection.

## Deferred context

Automatic stamping, tenant transfer, additional providers and shared/inherited/split entity
mappings remain unsupported. The optional PostgreSQL adapter supplies policy deployment from the
model and bounded read/write isolation; it requires
restricted runtime credentials and deployed policies. An interceptor alone does not provide
database enforcement.

## Consumer composition

The [HTTP setup](../../../samples/Wholesale/Api/README.md#restricted-logins-and-sales-row-security)
exercises finite native policy deployment under restricted credentials. Tenant equality is not
within-tenant permission; application authorization remains consumer-owned.
PostgreSQL checks unique, primary-key and foreign-key constraints against every row, whatever
the policies, so a write can reveal that a hidden row with the same key exists. It also refuses
`COPY FROM` into a table with row security in effect.
