# Add durable handoff and logical command receipts

Select this document when the requested behavior needs work to survive process loss,
independent module commits or ambiguous command completion. Modules alone do not imply messaging.

## Define the boundary

Name the sender, receiver, wire contract, admitted scope, logical action and failure behavior.
Decide whether delivery is a native local adapter or an external transport.
The application owns routes, queues/subscriptions, credentials, identity admission and workers.

Keep these identities distinct:

| Identity | Meaning |
| --- | --- |
| Entity/aggregate ID | Business resource |
| Logical command ID | One accepted action, reused after an uncertain response |
| Delivery MessageId | One retained outgoing/incoming envelope |
| Correlation/causation | Conversation and immediate cause |

## Outbox and inbox

The sender inserts an immutable outgoing envelope on the transaction that holds its business
changes, then saves and commits. Commit only when every write in the transaction succeeded.

A separately invoked dispatcher publishes retained messages outside the claim transaction.
Transport acceptance can be uncertain; delivery can repeat. Database fencing cannot recall an
external provider effect.

The receiver validates transport/wire/scope admission, durably retains intake and commits before
acknowledging transport. Each independently invoked inbox processing step writes local effects,
completion and any next outgoing message in one transaction, which the caller begins and
commits; follow its savepoint, failure-accounting and cancellation contract.

Use the callable storage/dispatch/processing roles directly or select the separate Hosting
package. The application decides polling, supervision and process restart. The module creates
its outbox and inbox tables in its own migration from the
[storage package's DDL](https://github.com/oxface/gloaming/blob/main/src/Gloaming.Messaging/Gloaming.Messaging.Postgres/README.md#tables);
the same native roles serve EF and plain ADO.NET code without consulting EF mappings. Consumers
can map columns for their own read models or policy deployment, but native operations don't
apply EF query filters.

Broker-free adapters must still preserve retained intent, stable identity, admitted intake and
recoverable response delivery. A direct independently committing method call alone does not.

Done: native tests prove producer rollback, receiver deduplication, redelivery after uncertain
acceptance, competing processing and recovery after process death.

For different deliveries targeting one entity, compose the native
[entity-work exclusion recipe](entity-work.md). It keeps a complete consumer key locked through
the original transaction; it does not supply FIFO, retained deduplication or business authority.

## Logical command receipts

Use receipts for an explicitly selected action whose accepted result must be recovered after a
lost response. The client/operator retains the action ID before sending and reuses it for that
same intent. A deliberate new action uses a new ID.

Authorize before exposing a retained result. In one transaction (ReadCommitted where the
database has it), acquire the full scope/operation/action key and compare stable
consumer-selected input. An existing result is decoded with a compatible reader; a new accepted
decision retains its result/reference on the same transaction, which commits it with the
business and outgoing changes.

The consumer owns comparison meaning, result format and readers, permissions, retention and
migration. Retain evidence for module lifetime under the current contract; explicit removal ends
duplicate protection. Unknown result formats must fail without re-executing the action.

Done: equal concurrent attempts commit one effect, changed input conflicts, rollback leaves
no completed receipt, and a fresh authorized retry recovers an uncertain committed result.

## Longer processes

Select the optional continuation runner only for its supported saved-method/request-reply model.
Business branching, compensation, response validation and operator authority stay in the module.
One pending request is supported. For parallel named replies, select the separate
[technical contribution protocol](https://github.com/oxface/gloaming/blob/main/src/Gloaming.Messaging/docs/contributions.md) and explicitly
choose participant/count policy and outcome messages. Business approval, strict deadline policy
and human-workflow assignment remain module decisions; no parallel workflow graph is supplied.

A due-time signal is an invitation to reconsider current business state, not authority to
complete a task. Generation/current-state checks remain necessary after cancellation or reassignment.
Select [finite due-time intents](https://github.com/oxface/gloaming/blob/main/src/Gloaming.Messaging/docs/due-intents.md) when a module
needs retained occurrence identity, suppression and bounded outbox handoff. The module still
owns its clock, source rules, transaction/save/commit and polling. This finite mechanism does
not supply a calendar, human assignment or workflow deadline policy.

Select the optional [recurrence module](https://github.com/oxface/gloaming/blob/main/src/Gloaming.Messaging/Gloaming.Messaging.Recurrence.EntityFrameworkCore.Postgres/README.md)
when repeated technical work needs retained planning progress. Pin and verify calendar inputs,
choose Skip/Coalesce/bounded CatchUp explicitly, and keep current-generation relevance in the
module. The module invokes planning/stopping in fresh native transactions; recurrence does not
install a worker or select business recipients and holidays.
