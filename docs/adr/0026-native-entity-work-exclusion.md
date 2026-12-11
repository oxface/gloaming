# ADR 0026: native entity-work exclusion

Date: 2026-10-24. Status: Implemented. This is application guidance; the 2026-12-09
amendment removed its executable proof.

## Context

Independent deliveries may target one consumer entity and require technical mutual exclusion.
The owner explicitly selected exclusion without FIFO, leaving business policy with consumers.
The native PostgreSQL transaction advisory-lock operation already owns acquisition/waiting,
cancellation and lock release. A public wrapper with the same lifetime and arguments would add
little depth while creating another supported library interface.

## Decision

Document an ordinary native consumer recipe instead of extracting a new reusable
mechanism. Cooperating writers share an unambiguous versioned full-key framing and separate
advisory namespace. Acquire before business decision reads in the original native transaction;
hold through state/outbox save and commit. Keep native constraints/concurrency guards.

Use transaction advisory locks, not pooled session locks. Equal keys exclude; a hash collision
adds contention. Different complete keys can proceed. Every writer must cooperate. Deployment,
key canonicalization/admission, bounded operation, retry/failure disposal and multi-key ordering
remain consumer responsibilities. No FIFO/fairness or retained duplicate evidence follows.

## Consequences

The recipe adds no package, library table, lock manager or worker runtime.
The [owning recipe](../../modular-monolith-patterns/entity-work.md) documents complete setup,
transaction and mixed-writer rollout obligations. Revisit extraction only when actual consumers
demonstrate repeated complexity beyond this native composition.

## Amendment 2026-12-09: untested example

The recipe was backed by an Npgsql-only worker fixture and provider/process tests inside the
Messaging integration suite. That proof exercised application code, not a Gloaming mechanism,
so the policy of [ADR 0030](0030-native-kafka-delivery-recipe.md) applies: the fixture and its
tests are removed. The recipe is an **untested example**. The adopting application owns proof
of its key protocol, exclusion and lock release, blocked-wait cancellation and fresh recovery,
and runtime permissions.
