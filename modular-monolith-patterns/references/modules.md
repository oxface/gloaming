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

## When a save loses a race

Another writer can commit between an operation's read and its save. The save then throws
`DbUpdateConcurrencyException`, or a conditional update changes no row. Roll back. What follows
depends on the caller:

- **The caller sent an expected version:** answer at once with a case of the
  [result](libraries.md#return-expected-failures-as-a-closed-result), such as `Conflict`. That
  version will not match again, and the caller has to see the new state before deciding.
- **The caller sent none, and the decision needs only current state:** the whole operation may run
  again, from its first read and with its permission checks. Set a limit, such as three attempts in
  total; never loop until it succeeds. After the last attempt, answer with the same case, not with
  an exception.
- **The operation runs in a message handler:** let the failure escape. The inbox worker runs the
  delivery again, and its [failure policy](messaging.md#dead-letters) sets the limit.

Run each attempt in a new scope, with its own context and transaction, and establish the actor and
tenant there again. Clearing the change tracker is not enough: a message that the failed attempt
enqueued stays in the open transaction and is sent as well.

Npgsql 11 also reports a deadlock (`40P01`) and a serialization failure (`40001`) as
`DbUpdateConcurrencyException`. Neither means that a version was stale, so do not answer them as a
conflict; the SQLSTATE is in the inner exceptions. For event streams,
[`EventStreamConflicts`](https://github.com/oxface/gloaming/blob/main/src/Gloaming.EventSourcing/Gloaming.EventSourcing.EntityFrameworkCore/README.md#classifying-a-lost-race)
makes this distinction.

## State-stored aggregates

Use ordinary domain classes or immutable state/candidates with native EF mappings.
Keep invariants, complete-candidate validation and optimistic versions in the module.
A generic repository, universal entity base and CQRS dispatcher are not required.

The aggregate and its value objects check the business rules. The operation loads the aggregate,
calls it, saves, and returns a result from Contracts. Wholesale's
[`DraftOrderAggregate`](https://github.com/oxface/gloaming/blob/main/samples/Wholesale/modules/Sales/Sales/DraftOrders/DraftOrderAggregate.cs)
turns input into `OrderLine` and `Money`, decides against its current lines and limit, and returns
the Contracts data. It is loaded from a separate EF row; mapping the domain class itself works too.

Choose native concurrency tokens for contested writes. Check expected versions at the business
boundary and [handle save-time concurrency](#when-a-save-loses-a-race) as well. Validate the
complete accepted change before mutating persisted state. Child/value mappings remain application
decisions.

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
