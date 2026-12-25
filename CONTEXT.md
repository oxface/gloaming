# Gloaming

The project's vocabulary for reusable capabilities, the applications that adopt them,
and the identity of work performed in those applications.

## Language

**Gloaming**:
The independently adoptable .NET libraries and the repository that develops them.
Wholesale is its reference application.

**Family**:
A reusable capability area with one documented contract, from which a consumer selects packages.
Its folder groups those packages and their documentation; the family itself is not a dependency
or application runtime.
_Avoid_: Application framework, umbrella package, module

**Package**:
One independently selectable NuGet package within a library family, with its own declared
dependencies and README contract. A consumer selects only the packages it needs.
_Avoid_: Family, module, project reference

**Application patterns**:
Documents describing a preferred consumer-owned application structure and implementation
tasks, adapted to the target repository and selected capabilities.
_Avoid_: Application runtime

**Reference application**:
A working application that proves and shows how selected capabilities work together. It is not
the structure to copy; the application patterns are.
_Avoid_: Reference sample, complete product, template

**Consumer**:
An application adopting selected library capabilities and its own application structure.
_Avoid_: Sample, business customer

**Capability**:
A behavior a package supplies for a consumer to select, such as the outbox, audit staging or
tenant ownership. A save capability is one the save coordinator runs: the context's model
declares it and the consumer registers it for that context.
_Avoid_: Plugin, feature flag, module

**Native**:
Belonging to the framework, driver or database that the consumer already uses, such as EF Core's
own transaction, and not supplied by Gloaming.
_Avoid_: Built-in, unmanaged code

**Save coordinator**:
The role of `Gloaming.EntityFrameworkCore`: one native EF interceptor per context, which registering
a save capability installs and which runs the save capabilities the context's model declares
([contract](src/Gloaming.EntityFrameworkCore/README.md)).
_Avoid_: Shared save composition, shared save integration, EF capability composition or
integration, unit of work

**Save guard**:
A capability's check that the save coordinator runs before EF writes
([contract](src/Gloaming.EntityFrameworkCore/README.md#execution-and-extension)).
_Avoid_: Save validation, validation middleware, authorization check

**Context lease**:
One use of a `DbContext` instance, identified by `DbContext.ContextId`. A pooled instance starts
a new lease each time it is rented. The save coordinator keeps the saves of each lease apart.
_Avoid_: Connection lease; "lease" alone, which means the outbox lease

**EventReactions**:
The Gloaming library family for local event capture and reactions, independent of an application's
domain model.
_Avoid_: DDD foundation, Reactive Streams

**Committed feed**:
An explicitly selected retained sequence of native source facts whose progress cannot skip an
earlier unresolved capturing transaction. Its publication order is technical, not domain causality.
_Avoid_: Allocated global identity, timestamp watermark, message delivery order

**Projection generation**:
One retained reducer compatibility identity, checkpoint and generation-qualified secondary output.
The consumer separately selects which generation its readers observe.
_Avoid_: Command aggregate, automatic reader deployment

**Outbox**:
The table in which a module commits outgoing messages together with its business changes, for
publication after the commit.
_Avoid_: Queue, message broker

**Inbox**:
The table in which a receiver commits incoming deliveries before it acknowledges them, for
processing afterwards.
_Avoid_: Queue, subscription

**Envelope**:
One message as Gloaming retains and hands it on: its payload together with its identity, name,
schema version and other metadata.
_Avoid_: Transport message

**Route**:
The key on an outgoing message that names where it goes. A dispatcher can be limited to selected
routes; the consumer maps a route to its transport.
_Avoid_: Queue name, subscription

**Subscription**:
The receiver's own name for one processing lane of an inbox, with one handler. Several
subscriptions can retain the same delivery independently.
_Avoid_: Broker queue

**Intake**:
Writing an incoming delivery to the inbox in the caller's transaction, or recognizing it as
already received. The transport is acknowledged only after that transaction commits.
_Avoid_: Processing, consumption

**Claim**:
A dispatcher's committed selection of one outbox message for one publication attempt. The claim
writes a lease.
_Avoid_: Lock

**Lease**:
The limited time for which a claim holds an outbox message, identified by a fresh token. Once it
expires, another dispatcher may claim the message.
_Avoid_: Row lock, context lease

**Fence**:
The condition that an outcome is recorded only while the message still carries the claim's lease
token, so a late publisher cannot overwrite its successor. It protects the database row, not
external effects.
_Avoid_: Lock, exactly-once delivery

**Store key**:
The type argument (`TStore`) that names one module's storage in every registration that takes one,
such as those of the outbox, the inbox and command receipts. EF consumers use their context type, as
tenant row security always does. A store uses the key only as a name.
_Avoid_: Connection name, tenant key

**Storage package**:
A package that implements a family's storage on one database with ADO.NET, such as
`Gloaming.Messaging.Postgres`.
_Avoid_: Provider, driver

**Table identity**:
The validated schema and table name that a storage package uses in its SQL.
_Avoid_: Store key, entity type

**Storage verification**:
The comparison of live storage with what the running Gloaming version needs, made when the application
asks for it and changing nothing. It covers one table, or everything that the application registered:
tables and deployed tenant row security ([contract](src/Gloaming.StorageVerification/README.md)).
_Avoid_: Health check, migration check, schema validation

**Admission**:
A check that accepts or refuses something before any work relies on it. Always say which one:
JSON or text admission bounds a value before it is stored; tenant admission decides whether the
caller may work in the requested tenant; identity admission decides whether an authenticated
identity may use the application. The consumer owns the last two.
_Avoid_: "Admission" alone, authentication

**Dead letter**:
A retained inbox delivery or outbox message excluded from automatic selection, either by the
consumer's failure policy or, when its retained envelope cannot be rebuilt, with the fixed
`materialization-failed` code. Outbox dead-letter state cannot retract external acceptance or
cancel an obsolete publisher already in flight.

**Redrive**:
An authorized operator's request that makes a dead letter eligible again, with the same identity
and payload. Its failures since the redrive are counted anew.
_Avoid_: Retry (an automatic further attempt), replay, resend

**Receipt generation**:
One lifetime of an inbox receipt, the retained evidence for one delivery, identified by
ReceiptId. A duplicate or a redrive keeps that generation. Deleting the receipt ends its duplicate
protection; receiving the delivery again then creates another generation.
_Avoid_: Message identity, operator authority

**Command receipt**:
Retained evidence for a consumer-selected logical action and its original business result.
Different deliveries may represent that same action. Equal retained attempts recover the result;
removing the evidence ends its duplicate protection. The receipt grants no authority.
_Avoid_: Inbox receipt, entity identity, current business state

**Occurrence**:
One planned instance of due or recurring work, with an identity of its own that stays the same
however often it is planned or released.
_Avoid_: Schedule, retry attempt

**Due intent**:
A retained finite occurrence and the original message to hand off when it becomes eligible.
Its occurrence identity is distinct from delivery identity; handoff does not prove the work
is still relevant or that its external effect completed.
_Avoid_: Retry delay, business deadline, recurring schedule

**Recurrence calendar**:
The rule that gives the due instants of repeated work, with a description that is stored and compared.
It reads neither the clock nor the machine's time zone.
_Avoid_: Schedule, business calendar

**Contribution set**:
One retained work generation with explicit named contributors, their original content and a
consumer-selected distinct count for technical completion. That completion is separate from
business acceptance, permission and approval.
_Avoid_: Human approval workflow, business quorum policy, delivery receipt

**Workflow**:
A retained process instance that runs a consumer's saved, typed methods one at a time
([contract](src/Gloaming.Messaging/docs/workflows.md)). Some guides call it a durable
continuation, because each step saves which method continues when the next message arrives.
_Avoid_: Workflow engine, saga orchestrator, continuation runner, agent workflow (the
`Gloaming.Agents.Workflows` packages start, resume and checkpoint Microsoft Agent Framework
workflows, a different thing)

**Tenant**:
The boundary within which an application's data and operations are isolated.
_Avoid_: Organization, membership

**Tenantless execution**:
Work deliberately performed outside a tenant boundary.
_Avoid_: Missing tenant, unrestricted access

**Policy-only table**:
A table that only a deployed PostgreSQL row security policy on its tenant column protects,
without EF tenant ownership, query filter or save guard.
Gloaming's audit, agent and conversation tables are the usual examples.
_Avoid_: Tenant-owned table, unprotected table

**Tenantless lane**:
A separate DbContext type and login for deliberate cross-tenant work under PostgreSQL row
security, whose only database authority is a deployed policy that names an exempt role.
_Avoid_: BYPASSRLS session, missing tenant

**Exempt role**:
A PostgreSQL role that a tenant context's model declares for a table, whose deployed exempt
policy lets it read and write every row of that table
([contract](src/Gloaming.Persistence/Gloaming.Persistence.EntityFrameworkCore.Postgres/README.md#tenantless-lanes)).
_Avoid_: Superuser, BYPASSRLS, privileged role in general

**Actor**:
The human or system identity performing the current operation, or its explicit anonymous
designation when no such identity is established. Anonymous work is deliberate; a missing actor
is an error.
_Avoid_: Initiator, authorized user, actor-model component

**Identified actor**:
A human or system actor whose identity is known to be present, as opposed to the anonymous
designation. It states who acts, not that the work is trusted or permitted.
_Avoid_: Authenticated user, authorized actor

**Initiator**:
The identity that originally caused work to begin, which may differ from its current actor.
_Avoid_: Executing actor, authority

The reference application's own domain terms (Access model, application user, external identity,
Organization, membership) are defined in the [Wholesale README](samples/Wholesale/README.md#vocabulary).
