# Library design conventions

Gloaming removes repeated technical complexity while consumers retain application authority.
Use these criteria when introducing or changing a library capability.

## Establish the obligation

Identify a concrete repeated failure or integration protocol in executable consumers.
Compare it with ordinary native APIs, including configuration, ordering, cleanup and
operational cost. A useful native application recipe can be the right outcome.
Keep domain rules, authorization policy and module Contracts in their owning application.

## Describe the complete adoption surface

State the selected dependencies, registration, native model, transaction/context ownership,
ordering, cancellation, failure disposal and deployment obligations. Show consumer code
using the public API. A fixed technical table or provider-specific mechanism is acceptable
when its supported model and constraints are explicit.

A deliberately invoked operation may own a bounded transaction or call consumer code.
Document exactly what is delegated. Other composition, schema/migration, transport and
operational decisions remain consumer-owned.

## Verify the contract

Provide independent expected outcomes and relevant failure proofs: native rollback and
concurrency, uncertain completion and process recovery where the capability claims them.
Before 1.0, do not add proofs for data stored by earlier Gloaming versions. A new package joins the package smoke consumer automatically,
and its dependencies need a reviewed row in the architecture tests' package table. Add
executable adoption in the owning suite or Wholesale when the capability needs it. Actual
provider tests establish provider support; an abstraction alone does not.

Code that two packages share is public API in the lowest package that owns the concept,
documented for capability and provider authors. Alternatively it moves into the single package
that uses it, or the two packages merge when they can't change independently. Packages share
no source, keep no copies and grant `InternalsVisibleTo` only to their own test assemblies
([ADR 0049](../adr/0049-package-boundaries-without-friend-access.md)).

Account for credentials, schema rollout, old/new writers and readers, stored identities,
retention and removal. Required gaps remain open until resolved or explicitly deferred.
Document supported limitations beside the owning package.

## Review and maintain

Deliver implementation, consumer usage, tests in the right suite, and documentation together.
Public interfaces and implementations receive owner review line by line. Record accepted
architecture decisions in ADRs; proposals do not become supported features through prose.
Keep essential consumer obligations in the local library contract rather than a work report.
