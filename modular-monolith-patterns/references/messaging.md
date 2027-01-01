# Messaging between modules

By default, a module calls another through its Contracts. Send a durable message instead when the
effect must survive the caller, or when the receiver may be slow or absent. When work changes more
than one module and no effect may be lost, send messages too, because
[no transaction spans two modules](data-ownership.md#no-transaction-across-modules): a message for
one step, a [workflow](#longer-processes) for several.
[Command receipts](#logical-command-receipts) solve a different problem: a client that lost the
response to its request.

## Choose by need

| Need | Use | Example |
| --- | --- | --- |
| An answer now, or a check before deciding | A Contracts call | Orders asks Stock whether an item exists |
| Both changes or neither | One module. If it is two, reconsider the boundary | An order and its lines |
| The other module must act, and it may happen later | A command message through the outbox | Orders tells Stock to reserve an item |
| Others may want to know | A [public event](events.md) through the outbox | Orders publishes `OrderPlaced`; Billing prepares the invoice |
| Several steps across modules, where a later one can fail | A [workflow](#longer-processes) | Reserve two items; release the first when the second is refused |
| A lost effect does not matter | A Contracts call after the commit. Write down that it can be lost | Stock updates a "popular items" count |

Two modules in one process still commit separately. When the process ends between the two commits,
a direct call loses the second effect, and nothing repeats it. A message is stored with the first
commit, so it is still there after a restart.

## Define the boundary

Name the sender, receiver, wire contract, admitted scope, logical action and failure behavior.
The application owns routes, queues/subscriptions, credentials, identity admission and workers.

One module owns each message type and keeps it in its Contracts:

| Message | Owner |
| --- | --- |
| Command | The module that receives it |
| Event | The module that publishes it |
| Reply | The module that answers |

A command and its reply therefore add one dependency to the
[module map](structure.md#module-map): the sender uses the receiver.

Keep these identities distinct:

| Identity | Meaning |
| --- | --- |
| Entity/aggregate ID | Business resource |
| Logical command ID | One accepted action, reused after an uncertain response |
| Delivery MessageId | One retained outgoing/incoming envelope |
| Correlation/causation | Conversation and immediate cause |

## Order and repeats

A message can arrive twice, and
[delivery is not first in, first out](https://github.com/oxface/gloaming/blob/main/src/Gloaming.Messaging/docs/outbox.md#dispatch).
The inbox recognizes a repeated delivery while it keeps the first one. It does not put messages in
order, so a message about changing state carries the entity's version. The receiver stores that
version with its copy and ignores a message whose version is not higher. The envelope has no
ordering key, because the outbox keeps no order that a broker could preserve.

## Outbox and inbox

The sender's operation [owns the transaction](modules.md#common-module-steps). It inserts an
immutable outgoing envelope beside its business changes, then saves and commits. Commit only when
every write in the transaction succeeded.

A separately invoked dispatcher publishes retained messages outside the claim transaction.
Transport acceptance can be uncertain; delivery can repeat. Database fencing cannot recall an
external provider effect.

The receiver validates transport/wire/scope admission, durably retains intake and commits before
acknowledging transport. Each independently invoked inbox processing step writes local effects,
completion and any next outgoing message in one transaction, which the caller begins and
commits; follow its savepoint, failure-accounting and cancellation contract.

Use the callable storage/dispatch/processing roles directly or select the separate Hosting
package. The application decides polling, supervision and process restart. The same native roles
serve EF and plain ADO.NET code. [Tables and migrations](data-ownership.md#tables-and-migrations)
says how the module creates its outbox and inbox tables.

Done: native tests prove producer rollback, receiver deduplication, redelivery after uncertain
acceptance, competing processing and recovery after process death.

For different deliveries targeting one entity, compose the native
[entity-work exclusion recipe](entity-work.md). It keeps a complete consumer key locked through
the original transaction; it does not supply FIFO, retained deduplication or business authority.

### Deliver inside one process

Start without a broker. The messages use the same outbox and inbox tables:

1. The sender's outbox dispatcher runs in the Worker. Its `IMessagePublisher` calls the receiver's
   intake, an operation in the receiver's Contracts, with the original message ID.
2. The intake opens a scope and transaction of its own, validates the message, stores it in the
   receiver's inbox, commits and returns. Returning means received, not done.
3. The receiver's inbox worker does the business work later. A reply returns the same way, through
   the receiver's own outbox.

The publisher belongs to the host. It uses Contracts only and makes no business decision. The
library does not fan a message out: when several modules subscribe to an event, your publisher calls
the intake of each before it returns.

[`Worker/Local`](https://github.com/oxface/gloaming/blob/main/samples/Wholesale/Worker/Local/README.md)
is a compiled example. Its
[process-recovery test](https://github.com/oxface/gloaming/blob/main/samples/Wholesale/IntegrationTests/Reservations/Local/ProcessRecoveryTests.cs)
kills the Worker before and after the receiver has stored a message. Each time, a new Worker
finishes the order and no stock is reserved twice.

### Add a broker

Add a broker when a second process needs the messages; it changes the publisher and the intake
adapter, not the module. Both use the broker's own client. A transport package holds the part that
[every application would repeat](https://github.com/oxface/gloaming/blob/main/docs/adr/0021-optional-rabbitmq-session-lifecycle.md):
it maps the envelope to the broker's message and back, and refuses an invalid message with a reason.

- [`Gloaming.Messaging.RabbitMQ`](https://github.com/oxface/gloaming/blob/main/src/Gloaming.Messaging/Gloaming.Messaging.RabbitMQ/README.md)
  also has an optional session that owns the connection and its channels.
- [`Gloaming.Messaging.Kafka`](https://github.com/oxface/gloaming/blob/main/src/Gloaming.Messaging/Gloaming.Messaging.Kafka/README.md)
  holds only the mapping.

Routing, topology, acknowledgement and the receive loop stay in the application. The
[Kafka recipe](kafka.md) shows them for Kafka, and Wholesale's
[broker worker](https://github.com/oxface/gloaming/blob/main/samples/Wholesale/Worker/Broker/README.md)
for RabbitMQ.

### Dead letters

Without a failure policy, a message whose handling or publication keeps failing is retried without
end. Register a policy that stops it, for example after a bounded number of attempts. It then stays
in its table as a dead letter, and the module that owns the table owns the dead letter:

| Dead letter in | Owner | Contract |
| --- | --- | --- |
| Inbox | The receiver | [Inbox recovery](https://github.com/oxface/gloaming/blob/main/src/Gloaming.Messaging/docs/inbox-recovery.md) |
| Outbox | The sender | [Outbox recovery](https://github.com/oxface/gloaming/blob/main/src/Gloaming.Messaging/docs/outbox-recovery.md) |

The owner raises an alert on it, fixes the cause and then retries the retained message. The other
module is not told, so a workflow that waits for the reply keeps waiting.

## Logical command receipts

Use receipts for an explicitly selected action whose accepted result must be recovered after a
lost response. The client/operator retains the action ID before sending and reuses it for that
same intent. A deliberate new action uses a new ID.

Authorize before exposing a retained result. In one transaction, at the
[isolation level the store requires](https://github.com/oxface/gloaming/blob/main/src/Gloaming.CommandReceipts/README.md#identity-concurrency-and-atomicity),
acquire the full scope/operation/action key and compare stable consumer-selected input. An existing
result is decoded with a compatible reader; a new accepted decision retains its result/reference on
the same transaction, which commits it with the business and outgoing changes.

The consumer owns comparison meaning, result format and readers, permissions, retention and
migration. Retain evidence for module lifetime under the current contract; explicit removal ends
duplicate protection. Unknown result formats must fail without re-executing the action.

Done: equal concurrent attempts commit one effect, changed input conflicts, rollback leaves
no completed receipt, and a fresh authorized retry recovers an uncertain committed result.

## Longer processes

A process of several steps across modules, often called a saga, is a workflow. The module that runs
it stores its progress. Each turn commits the new state and the next outgoing command in one
transaction of that module, and the reply continues from the saved step. Every module still commits
only its own changes, so undoing an earlier step is another command, which can also be refused.

Gloaming's
[workflows](https://github.com/oxface/gloaming/blob/main/src/Gloaming.Messaging/docs/workflows.md)
support this request-and-reply model, with or without EF. A step sends a command; it does not call
an operation that commits in another module. In the Wholesale sample,
[`ReservationWorkflow`](https://github.com/oxface/gloaming/blob/main/samples/Wholesale/modules/Sales/Sales/ReservationOrders/ReservationWorkflow.cs)
reserves two stock lines and releases the first when the second is refused.

Business branching, compensation, response validation and operator authority stay in the module.
One pending request is supported. For parallel named replies, select the separate
[technical contribution protocol](https://github.com/oxface/gloaming/blob/main/src/Gloaming.Messaging/docs/contributions.md) and explicitly
choose participant/count policy and outcome messages. Business approval, strict deadline policy
and human-workflow assignment remain module decisions; no parallel workflow graph is supplied.

A due-time signal is an invitation to reconsider current business state, not authority to
complete a task. Generation/current-state checks remain necessary after cancellation or reassignment.
Select [finite due intents](https://github.com/oxface/gloaming/blob/main/src/Gloaming.Messaging/docs/due-intents.md) when a module
needs retained occurrence identity, suppression and bounded outbox handoff. The module still
owns its source rules and the transaction that stages or suppresses. Release in a loop of the
module's, which owns the clock, transaction, commit and polling, or register the optional
[hosted worker](https://github.com/oxface/gloaming/blob/main/src/Gloaming.Messaging/Gloaming.Messaging.Hosting/README.md#release-due-intents).
The worker releases what is due by the host's clock and commits through the transaction source
that the application registers. It releases only the scopes that the application lists: a scope
that is not listed is never released. This finite mechanism does not supply a calendar, human
assignment or workflow deadline policy.

Select optional [recurrence](https://github.com/oxface/gloaming/blob/main/src/Gloaming.Messaging/docs/recurrence.md)
when repeated technical work needs retained planning progress. Pin and verify calendar inputs,
choose Skip/Coalesce/bounded CatchUp explicitly, and keep current-generation relevance in the
module. The module registers and stops a generation in its own transaction. Plan in a loop of
the module's, which owns the clock, transaction, commit and polling, or register the optional
[hosted worker](https://github.com/oxface/gloaming/blob/main/src/Gloaming.Messaging/Gloaming.Messaging.Hosting/README.md#plan-recurring-intents).
The worker only plans: a due-intent worker or a loop of the module's releases what it stages.
It plans by the host's clock and commits through the transaction source that the application
registers. It plans only the generations that the application lists: one that is not listed is
never planned, and listing one does not register it. Recurrence does not select business
recipients or holidays.
