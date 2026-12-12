# Persistence composition and capabilities

This family guide and package-local contracts describe supported ownership mappings, save integration and optional RLS.

## Supported composition

HasTenantOwnership configures a consumer-populated ownership property and context-bound equality
filter. ValidateTenantChanges detects missing/foreign ownership and changes to ownership before
protected saves. Native ownership concurrency predicates also reject detached targeting of a foreign
stored row. The supported configuration covers ordinary unshared single-table entities with native
string/GUID ownership keys, including native EF scalar, nested and optional complex values in
ordinary owner-table columns, alongside JSON complex values/collections; PostgreSQL is the
verified provider. Complex-only changes retain ordinary root ownership validation and concurrency.
The payload proofs also include record structs, nullable structs, primitive arrays/lists,
root primitive JSON collections, optional discriminator markers and converted non-tenant leaves.
Completed-model shape validation rejects excluded owned/inherited graphs before changed-entry
selection, including child-only writes. Both adapters share that classification.
See [relational setup and proof](../Gloaming.Persistence.EntityFrameworkCore/README.md#native-relational-complex-value-setup)
and [JSON compatibility](../Gloaming.Persistence.EntityFrameworkCore/README.md#native-json-value-setup-and-compatibility).

Select only the packages needed by the consumer:

- [Gloaming.Persistence.EntityFrameworkCore](../Gloaming.Persistence.EntityFrameworkCore/README.md)
- [Gloaming.Persistence.EntityFrameworkCore.Postgres](../Gloaming.Persistence.EntityFrameworkCore.Postgres/README.md):
  explicit `.WithRls(settingName)` and policy-only `WithRlsPolicy` selection, reviewed
  read/write policy migration helpers or model-derived scaffolding, a deployed-policy verifier,
  automatic admitted-tenant context using native EF interceptors (transaction-local by default,
  with opt-in connection scope and same-tenant adoption) and tenantless lanes with exempt-role
  policies.

## Consumer obligations

Consumers populate ownership, establish a fixed operation key, map entities and relationships, own
migrations and cover both sync/async saves through the documented shared capability binding
or explicit native save overrides. They choose tenant admission,
same-tenant foreign keys, separate edit-version tokens and final transactions/save/commit. The provider-independent
ownership package requires no Tenancy or ActorIdentity dependency. The optional PostgreSQL
adapter reads Tenancy core through the host-provided immutable accessor; admission and
within-tenant permissions remain consumer policy.

The package READMEs specify public types, explicit integration steps, errors and unsupported
configuration. Copying or referencing one package does not automatically install another
family's context or policy. Consumers keep DI lifetimes, host wiring and native dependency
selection visible.

An optional [Sales HTTP composition](../../../samples/Wholesale/Api/README.md#optional-sales-http-row-security)
exercises the PostgreSQL capability against six finite tables, including accepted profile
audit. The RLS adapter supports unconverted `string` ownership on PostgreSQL `text`/`varchar`
and unconverted `Guid` ownership on `uuid`; blank-padded character keys remain rejected.
Ownership validation uses one key type per context, so a context can't mix `string` and `Guid`
ownership; a `uuid`-owned context can still protect text tables, such as audit history, with
policy-only selection. Default HTTP/AppHost/transport rollout remains separate.

## Deferred context

Automatic stamping, tenant transfer, additional providers and shared/inherited/split entity
mappings remain unsupported. The optional PostgreSQL adapter supplies explicit policy operations,
opt-in policy scaffolding in EF migrations and bounded read/write isolation; it requires
restricted runtime credentials and deployed policies. An interceptor alone does not provide
database enforcement.

Deferred features need executable contract proofs before support can be claimed.

## Consumer composition

[Sales isolation tests](../../../samples/Wholesale/IntegrationTests/Scenarios/Cqrs/TenantIsolation/README.md)
and [HTTP setup](../../../samples/Wholesale/Api/README.md#optional-sales-http-row-security)
exercise finite native policy deployment and setting-forgery limits. Tenant equality is not
within-tenant permission; application authorization and default rollout remain consumer-owned.
