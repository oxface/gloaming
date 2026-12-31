# Glossary

The terms of Gloaming's documentation and public API, with one definition each. _Avoid_ lists words that
mean something else or are not used for it.

## The repository

**Gloaming**:
The .NET libraries in this repository, and the repository itself.

**Family**:
A folder of related packages with their documentation and tests, such as Messaging. It is not a package:
an application installs only the packages that it needs.
_Avoid_: Module, umbrella package

**Consumer**:
An application that uses Gloaming's packages, with its own structure. A guide calls it "your application".
_Avoid_: Customer, message consumer

**Application patterns**:
The documents in [`modular-monolith-patterns/`](modular-monolith-patterns/README.md), which describe a
structure for an application and the steps to build it.
_Avoid_: Template, application runtime

**Reference application**:
[Wholesale](samples/Wholesale/README.md), a sample application that shows families working together. It
is not the structure to copy; the application patterns are.
_Avoid_: Template

**Capability**:
Something that a package does for a consumer that chooses it, such as the outbox or tenant ownership. A
**save capability** is narrower: a guard or a preparation that the save coordinator runs.
_Avoid_: Plugin, feature flag

**Admission**:
A check that accepts or refuses something before any work relies on it. Always say which one:
JSON or text admission checks a value before it is stored; tenant admission decides whether the
caller may work in the requested tenant; identity admission decides whether an authenticated
identity may use the application. The last two are the consumer's.
_Avoid_: "Admission" alone, authentication

## Saving with EF Core

**Save coordinator**:
The one EF Core interceptor per context that runs the save capabilities which the context's model declares.
Registering a save capability installs it on the options that EF's dependency injection builds
([contract](src/Gloaming.EntityFrameworkCore/README.md#registration)).
_Avoid_: Unit of work

**Save guard**:
A save capability that checks what a context is about to save, and refuses it or lets it pass
([contract](src/Gloaming.EntityFrameworkCore/README.md#execution-and-extension)).
_Avoid_: Validation middleware, authorization check

**Context lease**:
One use of a `DbContext` instance. A pooled instance starts a new lease each time the pool hands it out, and
the save coordinator keeps the saves of each lease apart.
_Avoid_: "Lease" alone, which means the outbox lease

## Storage

**Storage package**:
A package that implements a family's storage on one database with ADO.NET, such as
`Gloaming.Messaging.Postgres`.
_Avoid_: Provider, driver

**Store key**:
The type argument (`TStore`) that names one module's storage in the registrations that take one, such as
those of the outbox, the inbox and command receipts. Those stores take any type, because they use the key
only as a name. Applications with EF Core use their context type, which
`Gloaming.Messaging.EntityFrameworkCore` and tenant row security require.
_Avoid_: Connection name, tenant key

**Storage verification**:
The comparison of live storage with what the running Gloaming version needs. It is made when the application
asks for it, and changes nothing ([contract](src/Gloaming.StorageVerification/README.md)).
_Avoid_: Health check, migration check

## Messages

**Envelope**:
One message as Gloaming stores it and hands it on: the payload with its ID, name, schema version and
other metadata. The committed feed uses the word for something else, its JSON copy of an event's row.
_Avoid_: Transport message

**Outbox**:
The table in which a module stores outgoing messages in the transaction of its business change, to be
published after the commit.
_Avoid_: Queue, message broker

**Route**:
The key on an outgoing message that names where it goes. The consumer's publisher maps it to an exchange, a
topic or an endpoint, and a dispatcher can be limited to selected routes.
_Avoid_: Queue name, subscription

**Claim**:
A dispatcher's committed selection of one or more outbox messages for one attempt to publish each. It
writes a lease.
_Avoid_: Lock

**Lease**:
The limited time for which a claim holds an outbox message, identified by a token that is new for each claim.
After it expires, another dispatcher may claim the message. An outcome is recorded only while the message
still carries the claim's token. That condition is the **fence**: it protects the row, not effects outside
the database.
_Avoid_: Row lock, context lease

**Inbox**:
The table in which a receiver stores incoming deliveries before it acknowledges them, to process them
afterwards.
_Avoid_: Queue, subscription

**Subscription**:
The receiver's name for one lane of an inbox, with one handler. Several subscriptions can each store the
same message.
_Avoid_: Broker queue

**Intake**:
Storing an incoming delivery in the inbox on the caller's transaction, or recognizing it as already
received. The receiver acknowledges the transport only after that transaction commits.
_Avoid_: Processing, consumption

**Processing step**:
One run over a subscription's eligible deliveries in one transaction, for one delivery or up to its
batch size. Its outcomes become durable together, with the commit.
_Avoid_: Dispatch, consumption

**Receipt generation**:
One lifetime of an inbox receipt, the stored row of one delivery, identified by its `ReceiptId`. A repeat
and a redrive keep it. After the row is deleted, the same message can be stored again, as another generation.
_Avoid_: Message ID, command receipt

**Dead letter**:
An inbox delivery or outbox message that isn't selected again until it is redriven, and stays stored until
it is discarded. The consumer's failure policy decides it, or Gloaming when the stored row no longer forms an envelope. It takes
nothing back that a transport has already accepted.

**Redrive**:
An operator's request that makes a dead letter eligible again, with the same identity and payload. Its
failures since the redrive are counted anew.
_Avoid_: Retry (an automatic further attempt), replay, resend

**Discard**:
An operator's request that deletes the stored row of a dead letter that nobody wants. Of a discarded
delivery nothing is left to recognize a repeat by.
_Avoid_: Purge, retention (the deletion of completed work by age)

**Due intent**:
A complete message for a later time, stored with the instant at which it becomes due. It can be suppressed
while it is pending; a release copies it into the outbox.
_Avoid_: Retry delay, deadline

**Occurrence**:
One planned instance of due or recurring work, with a key that is never used for another one.
_Avoid_: Schedule, retry attempt

**Recurrence calendar**:
The rule that gives the due instants of repeated work, with a description that is stored and compared. It
doesn't read the clock or the machine's local time zone.
_Avoid_: Schedule, business calendar

**Contribution set**:
One piece of work that waits for several named contributors. It stores what each of them adds, and enqueues
one message when the required number is reached, or another one if it times out first. The number is a
technical count, not an approval.
_Avoid_: Approval workflow, quorum policy

**Workflow**:
A stored process that runs one of the consumer's handlers at a time and saves which one continues when a
reply or signal arrives. Its guide also calls it a durable continuation
([contract](src/Gloaming.Messaging/docs/workflows.md)).
_Avoid_: Workflow engine, saga orchestrator, agent workflow (the `Gloaming.Agents.Workflows` packages run
Microsoft Agent Framework workflows, a different thing)

## Commands and events

**Command receipt**:
The stored input and result of one logical action, written in the transaction of its work. A retry with the
same key and input gets that result back for as long as the receipt is kept
([contract](src/Gloaming.CommandReceipts/README.md)).
_Avoid_: Inbox receipt, current business state

**Committed feed**:
A module's own committed events across all streams of a fixed set of tables, in one order, so that a reader's
progress never skips an event that commits later. The order is technical and says nothing about cause
([contract](src/Gloaming.EventSourcing/Gloaming.EventSourcing/README.md#committed-event-feed-contract)).
_Avoid_: Global sequence number, message delivery order

**Projection generation**:
One version of a projection over the committed feed, with a checkpoint of its own and output rows that carry
it. Readers use the generation that the consumer activated.
_Avoid_: Aggregate state

## Tenants and actors

**Tenant**:
The boundary within which an application's data and operations are kept apart. The application can call it an
organization or a workspace.
_Avoid_: Membership

**Tenantless execution**:
Work that is deliberately outside every tenant. It gets no access to the data of all tenants by that.
_Avoid_: Missing tenant, unrestricted access

**Policy-only table**:
A table whose tenants only a deployed PostgreSQL row security policy keeps apart, without the EF ownership
filter and guard. Usual ones are the audit, agent and conversation tables
([contract](src/Gloaming.Tenancy/Gloaming.Tenancy.EntityFrameworkCore.Postgres/README.md#policy-only-tables)).
_Avoid_: Tenant-owned table, unprotected table

**Tenantless lane**:
A context type and a login of its own for work on the rows of all tenants under PostgreSQL row security. Its
access comes only from an exempt role
([contract](src/Gloaming.Tenancy/Gloaming.Tenancy.EntityFrameworkCore.Postgres/README.md#tenantless-lanes)).
_Avoid_: `BYPASSRLS` login, missing tenant

**Exempt role**:
A PostgreSQL role that a tenant context's model names for a table, and whose deployed policy lets it read and
write the rows of every tenant there, as far as its grants and any restrictive policies allow.
_Avoid_: Superuser, `BYPASSRLS`

**Actor**:
The human or system that performs the current operation, or the explicit anonymous one. Anonymous work is
deliberate; a missing actor is an error.
_Avoid_: Initiator, authorized user, the actor model of concurrency

**Identified actor**:
A human or system actor, as opposed to the anonymous one. It says who acts, not that the work is trusted or
permitted.
_Avoid_: Authenticated user, authorized actor

**Initiator**:
The identity that caused the work, when it is known. It can differ from the actor and grants no authority.
_Avoid_: Executing actor

The terms of the sample application, such as Organization and membership, are in the
[Wholesale README](samples/Wholesale/README.md#vocabulary).
