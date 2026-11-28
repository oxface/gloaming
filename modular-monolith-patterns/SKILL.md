---
name: modular-monolith-patterns
description: Initialize or adapt a .NET modular monolith, add business modules and aggregates, or wire durable handoff using consumer-owned Contracts, persistence and native hosts.
---

Use these application patterns for the requested module map and behavior. The target
repository's instructions and explicit user choices take precedence over the defaults.

Start with [the application workflow](README.md#start-here) and
[module ownership](structure.md). Inspect the existing solution and working changes before
choosing projects or dependencies. Establish the requested business boundaries and persistence
choice per aggregate; additional process stages require application requirements.

Read only the branches needed for the requested change:

- Host initialization: [bootstrap](bootstrap.md), plus the
  [.NET/React/Vite profile](dotnet-react-vite.md) when that browser stack is selected.
- Module or aggregate work: [modules](modules.md). For a first protected state-stored
  operation, use [the first-module walkthrough](first-module.md).
- Durable cross-module work: [messaging](messaging.md). Select the
  [Kafka recipe](kafka.md), [entity-work exclusion](entity-work.md) or
  [PostgreSQL wakeups](postgres-wakeups.md) when their protocols are needed.
- Gloaming adoption: [library integration](gloaming.md), checked against the package
  versions actually consumed. Application structure and business policy remain consumer-owned.

Complete [verification](verification.md) for the selected path. Deliver an executable
consumer operation, relevant failure proofs and an application architecture record identifying
module, schema, credential and transaction ownership. Report executed checks, remaining
configuration and supported limits; project scaffolding alone does not establish working behavior.
