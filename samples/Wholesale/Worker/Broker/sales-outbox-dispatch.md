# Restricted Sales outbox dispatch

The Wholesale Worker includes an optional `dispatch-sales` role. It runs the existing native
PostgreSQL outbox worker and RabbitMQ Sales command publisher with a separate database
login. Its [context](SalesOutboxDbContext.cs) maps only `sales.outbox_messages`; it registers
no business context, tenant accessor, inbox processing or deadline worker. The ordinary
combined `run` role remains available and retains its existing credential composition.

This is the delivery boundary around tenant-scoped business operations. Dispatch needs to
read committed messages for different tenants. Under the
[reply policies](sales-inbox-rls.md#selected-persistence-and-permissions), the read policy admits
every queued row to a role with table-wide SELECT, which this login holds, and delivery UPDATE
stays global; a producer with column SELECT reads only its operation tenant's rows. On a database
with the reply policies, dispatch startup verifies that exact read expression, so apply the reply
policy migrations before starting it.
This context does not install `.UseRls()` or a synthetic tenantless business scope. The dispatch login
has no BYPASSRLS, ownership or access to the RLS-protected Sales business tables. Business
operations still establish their own immutable actor/tenant context and own their commits.
The separate [HTTP composition](../../Api/README.md) covers seven business tables;
this dispatch role does not extend those policies to all workflow business state.

## Setup and run

Use the existing [explicit workflow setup](README.md#run-the-executable) first, or an existing
Sales database migrated by its owner. Broker queues must already exist before dispatch starts.
The new finite setup role neither migrates nor seeds and needs no broker connection:

```sh
ConnectionStrings__SalesDispatchSetup='Host=localhost;Database=sales;Username=postgres;Password=local-owner' \
ConnectionStrings__SalesDispatch='Host=localhost;Database=sales;Username=wholesale_sales_dispatch;Password=local-dispatch' \
  dotnet run --project samples/Wholesale/Worker -- --role setup-sales-dispatch
```

Only this finite process receives `SalesDispatchSetup`, using the existing outbox table
owner with role-creation authority. It creates a new restricted LOGIN and grants access in
one transaction, commits, then verifies the actual runtime connection. Existing role names
cause failure; no password rotation, role reconciliation or migration is attempted. Failure
of the post-commit connection/verification can leave the new login/grants installed. Production
operators own role lifecycle, database CONNECT policy, credentials and deployment.

Start the worker in a separate environment containing its runtime and broker connections:

```sh
ConnectionStrings__SalesDispatch='Host=localhost;Database=sales;Username=wholesale_sales_dispatch;Password=local-dispatch' \
ConnectionStrings__RabbitMq='amqp://local:local@localhost:5672' \
QueuePrefix=wf1 \
  dotnet run --project samples/Wholesale/Worker -- --role dispatch-sales
```

Remove these inherited variables from the worker's environment:

- `ConnectionStrings__SalesDispatchSetup`
- `ConnectionStrings__SalesReplies`
- `ConnectionStrings__SalesRepliesSetup`
- `ConnectionStrings__Sales`
- `ConnectionStrings__Inventory`
- `ConnectionStrings__Access`
- `ConnectionStrings__Setup`
- `ConnectionStrings__SalesMigrations`
- `Parameters__postgres-password`

The worker rejects nonempty values for these keys before opening any connection. This check
covers only the listed keys; it does not detect credentials under other names.

Startup verifies the actual login, effective table/column grants and the existing outbox,
then passively checks the existing workflow queues. It creates no storage or queues. It accepts
the ordinary unprotected queue or the explicit command policies installed by the optional
[RLS reply processor](sales-inbox-rls.md): tenant-checked INSERT, SELECT that is global for a role with table-wide SELECT and
otherwise tenant-scoped, and delivery UPDATE.
Other RLS policy inventories reject; this role never disables policies. Its grants still deny
INSERT and limit UPDATE to delivery columns. The existing broker
adapter opens its normal channels and checks all five workflow queues; narrower broker ACLs
and a publisher-specific topology are separate work. Existing ServiceDefaults and optional
messaging/RabbitMQ telemetry subscriptions are retained.

## Database protection and limits

| Target | Allowed | Denied / limitation |
| --- | --- | --- |
| Outbox envelopes | SELECT all rows, including payloads for every queued tenant and retained completed messages. | No INSERT, DELETE or TRUNCATE. No UPDATE of IDs, owner, payload, route, schema version, attribution/trace fields or enqueue timestamp. |
| Delivery state | UPDATE `lease_token`, `lease_until`, `attempts`, `available_at`, `dispatched_at`, `revision`, `failure_count`, `failures_since_redrive`, `last_failed_at`, `last_failure_code`, `dead_lettered_at`. | No UPDATE on operator-only `redrive_count`/`last_redriven_at`. These privileges do not prove publication or enforce legal transitions. A compromised dispatcher can manipulate permitted delivery fields or publish readable payloads. |
| Other application relations | No effective table/column or sequence access in the connected database. | Startup checks current non-system relation grants, including PUBLIC and column grants. It does not certify every database, function, extension, SECURITY DEFINER path, trigger body or future privilege change. |
| Authority | Sales schema USAGE and the existing native delivery transactions. | No superuser, BYPASSRLS, role membership, database/schema creation, role/database administration, replication or grant options on the outbox. |
| Tenant scope | Queue delivery deliberately scans all tenants without an operation tenant context. | This is transport authority, not cross-tenant business access or within-tenant authorization. A forged tenant GUC does not confer missing table privileges. |
| Publication / recovery | Existing committed claim, confirmed mandatory publication, then separate conditional completion transaction. | At least once; death after publication can redeliver the same MessageId. Inbox deduplication remains the receiver's responsibility. |

Column privileges are native PostgreSQL grants. A table-level UPDATE grant would override
column restrictions; startup therefore checks both levels using the native
[privilege inquiry functions](https://www.postgresql.org/docs/18/functions-info.html#FUNCTIONS-INFO-ACCESS-TABLE).
[PostgreSQL GRANT](https://www.postgresql.org/docs/18/sql-grant.html) also explains PUBLIC,
ownership and grant options. RLS protects permitted row access and remains separate from
these object privileges; its owner/superuser/BYPASSRLS exceptions are described in
[PostgreSQL row security](https://www.postgresql.org/docs/18/ddl-rowsecurity.html).

The role is not passed to the HTTP API or the ordinary workflow `run` process. Native hosting
owns shutdown; each dispatch attempt still gets a fresh scope. Lease duration is ten
seconds and failed publication delays availability by one second. Durable publisher-exception
accounting is required. This role uses the default indefinite retry and registers
no failure policy or operator store. Other consumers can independently select
[dead-letter policy and authorized inspection/retry](../../../../src/Gloaming.Messaging/docs/outbox-recovery.md).
This composition supplies no lease renewal, exactly-once delivery, production provisioning or
default rollout.

Finite provisioning rejects existing role names and startup performs no DDL. Its effective-grant
check rejects missing accounting privileges and extra operator-column privileges. Neither the
dispatch login nor its runtime environment gains producer or business credentials.

An unconfirmed failure-accounting write throws OutboxFailureAccountingException and faults
the optional worker without another poll. Native host supervision owns shutdown; repair grants/
storage before restarting. An accounting commit response may be lost after a real commit;
fresh storage determines the retained state. Completion failures remain ambiguous and are
never counted as publisher failures.

Run the Wholesale integration suite for dispatch and workflow proofs. Context selection,
role grants and executable composition remain sample policy. The
[outbox recovery contract](../../../../src/Gloaming.Messaging/docs/outbox-recovery.md)
describes library failure accounting, inspection and conditional retry.

## Backlog inspection

Inspect using the same admitted runtime credential without opening a broker or starting dispatch:

```sh
ConnectionStrings__SalesDispatch='Host=localhost;Database=sales;Username=wholesale_sales_dispatch;Password=local-dispatch' \
  dotnet run --project samples/Wholesale/Worker -- --role inspect-sales-outbox
```

The finite role retains the existing credential/environment verification. It prints one JSON
line per fixed Inventory command route: inventory.issue-stock, inventory.reserve-stock and
inventory.release-reservation. Each line contains RouteKey and a detached Backlog snapshot;
the three reads have independent observation times. No claims, counter updates, payloads,
tenant identities or broker connections are involved. Existing dispatch SELECT privileges
suffice; there is no grant/schema change. A failed query fails inspection rather than
reporting an empty queue. Native grants/RLS still define visible rows across tenants.

Pending is partitioned into Eligible, Delayed and Leased; DeadLetters is separate.
These observations neither establish transport acceptance nor reserve work. The
[family contract](../../../../src/Gloaming.Messaging/docs/outbox-observability.md) defines
database-clock age, metadata-only reader grants and native consumer health/metrics.
