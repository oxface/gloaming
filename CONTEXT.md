# Gloaming

The project's vocabulary for reusable capabilities, the applications that adopt them,
and the identity of work performed in those applications.

## Language

**Gloaming**:
The independently adoptable .NET libraries and the repository that develops them.
Wholesale is the reference application.

**Library family**:
A reusable capability area with one documented contract, from which a consumer selects packages.
Its folder groups those packages and their documentation; the family itself is not a dependency
or application runtime.
_Avoid_: Application framework, umbrella package, module

**Package**:
One independently selectable NuGet package within a library family, with its own declared
dependencies and README contract. A consumer selects only the packages it needs.
_Avoid_: Library family, module, project reference

**Application patterns**:
Documents describing a preferred consumer-owned application structure and implementation
tasks, adapted to the target repository and selected capabilities.
_Avoid_: Application runtime

**Reference application**:
A working application used to prove behavior and demonstrate how selected capabilities
compose together.
_Avoid_: Reference sample, complete product

**Consumer**:
An application adopting selected library capabilities and its own application structure.
_Avoid_: Sample, business customer

**Capability**:
A behavior a package supplies for a consumer to select, such as the outbox, audit staging or
tenant ownership. A save capability is one the save coordinator runs: the context's model
declares it and the consumer registers it for that context.
_Avoid_: Plugin, feature flag, module

**Save coordinator**:
The role of `Gloaming.EntityFrameworkCore`: one native EF interceptor that the consumer installs
per context with `ConfigureGloamingCapabilities`. On each save it runs the preparation and save
guards of the capabilities the context's model declares, and refuses the save when one has no
registration. Save capabilities take part in a save only through it; it never begins, commits or
rolls back a transaction.
_Avoid_: Shared save composition, shared save integration, EF capability composition or
integration, unit of work

**Save guard**:
A capability's check that the save coordinator runs before EF writes. It can only reject the
save, and it sees tracked entries, not raw SQL or bulk writes.
_Avoid_: Validation middleware, authorization check

**Staged participation**:
Rows that a capability stages in the caller's native transaction for the caller to save and
commit, and the evidence its save guard uses to accept only those rows, in the same context
lease and transaction. Capability authors use the API in
`Gloaming.EntityFrameworkCore.CapabilityAuthoring`.
_Avoid_: Ambient unit of work, deferred write

**Context lease**:
One use of a `DbContext` instance, identified by `DbContext.ContextId`. A pooled instance starts
a new lease each time it is rented. Staged participation belongs to one lease.
_Avoid_: Connection lease, outbox lease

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

**Dead letter**:
A retained inbox delivery or outbox message excluded from automatic selection, either by the
consumer's failure policy or, when its retained envelope cannot be rebuilt, with the fixed
`materialization-failed` code. Authorized operator retry makes the same retained work eligible
again, preserving identity and payload. Outbox dead-letter state cannot retract external
acceptance or cancel an obsolete publisher already in flight.

**Inbox receipt**:
The receiver's retained evidence for one delivery in a subscription and producer namespace.
Deleting a processed receipt ends its delivery-deduplication evidence; an old delivery may
then be received and processed again.

**Receipt generation**:
One lifetime of an inbox receipt, identified by ReceiptId. A duplicate or operator retry
keeps that generation; receiving the delivery after receipt deletion creates another.
_Avoid_: Message identity, operator authority

**Command receipt**:
Retained evidence for a consumer-selected logical action and its original business result.
Different deliveries may represent that same action. Equal retained attempts recover the result;
removing the evidence ends its duplicate protection. The receipt grants no authority.
_Avoid_: Inbox receipt, entity identity, current business state

**Due intent**:
A retained finite occurrence and the original message to hand off when it becomes eligible.
Its occurrence identity is distinct from delivery identity; handoff does not prove the work
is still relevant or that its external effect completed.
_Avoid_: Due-time intent, retry delay, business deadline, recurring schedule

**Recurring generation**:
One immutable version of a recurring schedule, with retained planning progress and stable nominal
occurrence identities. Another generation does not implicitly supersede its business relevance.
_Avoid_: Current business schedule, retry attempt, mutable calendar

**Contribution set**:
One retained work generation with explicit named contributors, their original content and a
consumer-selected distinct count for technical completion. That completion is separate from
business acceptance, permission and approval.
_Avoid_: Human approval workflow, business quorum policy, delivery receipt

**Durable continuation**:
A retained process instance that runs a consumer's saved, typed methods one at a time. It has at
most one pending request; a reply or signal invokes only the continuation saved with it, and the
next request is enqueued in the same transaction. Its package and types use the code name
Workflow (the `Gloaming.Messaging.Workflows.EntityFrameworkCore` package and the
`Gloaming.Messaging.Workflows` namespace, with `IWorkflow<TStart,TState>`), so
"workflow table" and "workflow type" name its parts.
_Avoid_: Workflow engine, saga orchestrator, agent workflow (the `Gloaming.Agents.Workflows`
packages start, resume and checkpoint Microsoft Agent Framework workflows, a different thing)

**Tenant**:
The boundary within which an application's data and operations are isolated.
_Avoid_: Organization, membership

**Tenantless execution**:
Work deliberately performed outside a tenant boundary.
_Avoid_: Missing tenant, unrestricted access

**Policy-only table**:
A table that only a deployed PostgreSQL row security policy on its tenant column protects,
selected with `WithRlsPolicy`, without EF tenant ownership, query filter or save validation.
Gloaming's audit, agent and conversation tables are the usual examples.
_Avoid_: Tenant-owned table, unprotected table

**Tenantless lane**:
A separate DbContext type and login for deliberate cross-tenant work under PostgreSQL row
security, whose only database authority is a deployed policy that names an exempt role.
_Avoid_: BYPASSRLS session, missing tenant

**Exempt role**:
A PostgreSQL role that a tenant context's model declares for a table; the deployed exempt policy
lets sessions holding it read and write every row of that table. The runtime tenant login must
not hold it.
_Avoid_: Superuser, BYPASSRLS, privileged role in general

**Actor**:
The human or system identity performing the current operation, or its explicit anonymous
designation when no such identity is established.
_Avoid_: Initiator, authorized user, actor-model component

**Anonymous execution**:
Work deliberately performed without an identified human or system actor.
_Avoid_: Missing actor, tenantless execution

**Initiator**:
The identity that originally caused work to begin, which may differ from its current actor.
_Avoid_: Executing actor, authority

The reference application's own domain terms (Access model, application user, external identity,
Organization, membership) are defined in the [Wholesale README](samples/Wholesale/README.md#vocabulary).
