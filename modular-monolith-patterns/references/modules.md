# Add modules and aggregate roots

Use [structure](structure.md) for project boundaries. Interpret persistence per aggregate from
the request; ordinary EF state is the default. A module can use more than one persistence style
while retaining one clear native transaction owner.

## Common module steps

1. Create the implementation and Contracts projects, with
   [feature folders](structure.md#feature-folders). Define the requested aggregate roots and a small
   application-facing command/query API. Keep business inputs/results free from EF and persistence
   implementation types. Add the modules it uses to the [module map](structure.md#module-map).
2. Add a scoped native DbContext with its own schema, migrations history, connection and
   [restricted role](data-ownership.md#a-schema-and-a-role-per-module). The host supplies the
   connection options to explicit module registration.
3. Implement current resource permission checks in the application operation. Use the
   application-admitted actor and tenant; neither replaces resource authorization.
4. Make public commands return after their chosen local transaction commits. The module
   application service normally owns the native transaction, save/commit and failure disposal.
   If the application deliberately selects caller-owned staging instead, expose that contract
   explicitly and keep commit ownership visible in its adapter.
5. Map HTTP/worker ingress through the module's Contracts. Native endpoint style,
   [input validation](libraries.md#validate-input-at-the-edge) and the mapping of
   [results](libraries.md#return-expected-failures-as-a-closed-result) to status codes belong to the
   host. Inter-module calls use Contracts and preserve module ownership.
6. Add migrations and meaningful operation/isolation/rollback tests before considering the
   module ready. Update the application's architecture page.

An operation performs its accepted business changes and selected audit/outbox/receipt writes
in the same owning transaction. On failure or uncertain commit, dispose the transaction/context
and reconcile from fresh state. Independent module commits have independent recovery obligations.

## State-stored aggregates

Use ordinary domain classes or immutable state/candidates with native EF mappings.
Keep invariants, complete-candidate validation and optimistic versions in the module.
A generic repository, universal entity base and CQRS dispatcher are not required.

Choose native concurrency tokens for contested writes. Check expected versions at the business
boundary and handle save-time concurrency as well. Validate the complete accepted change before
mutating persisted state. Child/value mappings remain application decisions.

For multitenant data, select [tenant ownership and its save guard](gloaming.md) and include tenant
identity in all relevant keys/predicates. A query filter alone does not protect detached updates,
relationships or raw SQL. Use native constraints and selected RLS where the threat model requires.

Done: create/load and the selected mutation preserve invariants, ownership and versions;
stale/invalid changes and rollback leave committed state unchanged.

## Event-sourced aggregates

Follow [event sourcing](event-sourcing.md). Read it before the first event is stored: how to erase
personal data cannot be decided later. State-stored aggregates in other modules take no
event-sourcing dependency.

## Cross-module behavior

Call the other module's Contracts by default. [Messaging](messaging.md#choose-by-need) says when a
durable message or a workflow is needed instead.
