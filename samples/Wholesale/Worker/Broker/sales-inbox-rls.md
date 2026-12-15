# Admitted Sales reservation replies under RLS

The optional `process-sales-replies` role processes retained reservation outcomes using
the existing PostgreSQL inbox processor and worker. Each process serves one Organization from
its configured [admitted Organizations](../../modules/Access/README.md#admitted-organizations);
replicas may compete for that Organization. Every attempt gets its own immutable tenant and
`sales.reservation-worker` system actor through scoped DI factories. This policy supplies no
dynamic tenant discovery, human membership lookup or initiator impersonation.

The existing processor begins its native transaction, and the existing `.UseRls()` interceptor
automatically establishes `app.tenant_key` before its raw claim SQL runs. RLS restricts that
claim to the admitted tenant. The module's admitted entry validates the reply and requires the
matching established tenant/system actor; it does not initialize them again. Workflow effects,
the next outgoing command and inbox completion retain one save/commit boundary. A handler, save
or completion failure rolls local work back to a savepoint established after delivery locking. It
records failure metadata under the retained lock and admitted tenant, then commits only that
accounting. The default policy defers such work; a reply whose retained envelope cannot be rebuilt
is dead-lettered with `materialization-failed` under the same lock instead. This host registers no
stop policy or operator recovery. It discards the scope before
each next attempt. See [inbox recovery](../../../../src/Gloaming.Messaging/docs/inbox-recovery.md).

## Explicit setup and execution

Native inbox recovery uses the columns that the Sales migrations create. The restricted reply
role has UPDATE on `processed_at`, `available_at`, `revision`, `failure_count`,
`failures_since_redrive`, `last_failed_at`, `last_failure_code` and `dead_lettered_at`; it has no
redrive count/time rights. On the outbox it has INSERT, plus SELECT on the generated insertion
defaults `queued_at`, `available_at`, `revision`, `failure_count`, `failures_since_redrive` and
`redrive_count`, which EF reads through INSERT RETURNING, and on `message_id`, by which the outbox
guard reads a saved row back when the processor saves again. It has no outbox payload SELECT or
lifecycle UPDATE authority. Finite setup grants this exact inventory and startup validates it.
Setup is not a grant reconciler: changing an already provisioned role is an explicit owner action.
A role provisioned without SELECT on `message_id` fails startup validation until its owner grants it.
See [outbox recovery](../../../../src/Gloaming.Messaging/docs/outbox-recovery.md).

First apply the [module/queue setup](README.md#run-the-executable). The finite setup mode
operates on those tables and needs no broker or Inventory connection:

```sh
ConnectionStrings__SalesRepliesSetup='Host=localhost;Database=sales;Username=postgres;Password=local-owner' \
ConnectionStrings__SalesReplies='Host=localhost;Database=sales;Username=wholesale_sales_replies;Password=local-replies' \
  dotnet run --project samples/Wholesale/Worker -- --role setup-sales-replies
```

The table owner needs role-creation authority. Setup first applies the workflow and inbox tenant
policies from the reply model and the
[Sales reply policy migration](../../modules/Sales/Sales/RowSecurity/ReplyPolicies/20261211033837_EnableReplyPolicies.cs)
of outbox policies, including its tenant-scoped producer reads. The migration has its own history
table, `sales."__EFReplyPolicyMigrationsHistory"`, so the ordinary Sales migration stays
policy-free.
One native transaction then creates a new LOGIN with its
grants and commits. Separate actual-runtime connections verify the finite role/policy
inventory afterward. A later failure can leave the applied policies, or the whole setup,
installed. An existing role, or policies installed outside these sets, fail setup or its
verification rather than being reconciled: `ApplyAsync` replaces only the reserved tenant
policies, and the outbox migration refuses existing policies of its names. There is no password
rotation, grant upgrade, backfill or automatic repair protocol.

Start each worker with its runtime connection, the admitted Organizations and its Organization:

```sh
ConnectionStrings__SalesReplies='Host=localhost;Database=sales;Username=wholesale_sales_replies;Password=local-replies' \
AdmittedOrganizations__0=wholesale-alpha AdmittedOrganizations__1=wholesale-beta \
Organization=wholesale-alpha \
  dotnet run --project samples/Wholesale/Worker -- --role process-sales-replies
```

Start a separate instance with `Organization=wholesale-beta` for Beta. A missing admitted set or
an unconfigured, differently cased or whitespace-modified Organization rejects before database
connections. Any other nonempty connection string, including the setup and broker ones, and
`Parameters__postgres-password` reject before any connection, through the
[guard](../../ServiceDefaults/HostCredentials.cs) every restricted Wholesale host shares.
Other secret names are not detected; this is not a sandbox against arbitrary secrets. The processor needs no broker configuration and
never creates tables, queues or runtime roles.

Broker intake and starting new workflows remain separate authorities. The real-broker proof
retains an Inventory reply through the existing receiver, then processes it in this restricted
child process. It does not provide a new restricted broker intake host or production broker ACLs.
The Sales operator roles (`start`, `read`, `reserve-order`, `read-order` and
`retry-compensation`) serve one Organization and register Sales with `AddSalesOperatorDatabase`,
whose `.UseRls()` sets `app.tenant_key` on every transaction and on each connection EF opens for
a read outside one, so they keep working once the reply policies are applied. The ordinary
combined `run` role runs on the worker's restricted Sales login without `.UseRls()`, because it
serves every admitted Organization; it establishes no tenant setting and is not the selected RLS
processor. Once the reply policies are applied, it sees no Sales workflow or inbox rows and its
workflow and outbox writes fail the policies, so run it only against Sales storage without the
reply policies.

## Selected persistence and permissions

The host calls `AddSalesReservationReplyProcessing(runtime, admitted, organization)` once, with
the admitted Organizations and the one it serves. It registers
scoped established contexts, `AddSalesReservationReplyDatabase` and `AddAdmittedStockReservationReplies`.
Program then adds the existing inbox worker. There is no per-message manual database-context call,
new transaction owner, adopted transaction or Gloaming interface.

Native EF `ReplaceService<IModelCustomizer, …>` selects a stateless model customizer: the
reply registration calls `SalesDatabase.AddRowSecurity`, which adds the ordinary capability
registrations, replaces the model customizer and installs `.UseRls()`. The customizer adds
`HasTenantOwnership(...).WithRls(SalesRowSecurityPolicies.TenantSetting)`
(`app.tenant_key`) to workflow rows and
selects the inbox's existing ownership mapping. Existing query filters, save guards and workflow
concurrency remain. This model is separate from the HTTP eight-table profile and ordinary Sales.
The workflow table's physical nullable `TenantKey` column is not migrated: tenantless stored
rows are denied by the policies, and this selected model requires a tenant.

| Target | Runtime authority | Protection / limitation |
| --- | --- | --- |
| `workflow_instances` | SELECT and UPDATE. | ENABLE/FORCE with tenant equality in USING/WITH CHECK; raw/bulk/filter bypass stays tenant-scoped. No INSERT/DELETE or within-tenant workflow-type/field permission policy. |
| `inbox_messages` | SELECT; UPDATE completion, availability, revision, failure counts/code/time and dead-letter state. | ENABLE/FORCE restricts selection, completion and accounting to the admitted tenant. No intake INSERT, redrive count/time UPDATE, envelope mutation or DELETE. Same-tenant subscriptions are not a separate database permission boundary. |
| `outbox_messages` append | INSERT; SELECT `message_id`, generated timestamps and initial recovery counters. | ENABLE/FORCE with tenant equality for INSERT WITH CHECK, and for SELECT by any role without table-wide SELECT. Missing/foreign context rejects native writes and hides other tenants' queued rows, including their `message_id`. Tracked outgoing ownership/save validation remains. Payloads are not readable. |
| Outbox delivery | Processor has no lifecycle UPDATE or payload SELECT. | The read policy admits every row to a role with table-wide SELECT, and the delivery UPDATE policy stays global. The separately granted dispatcher, which holds that SELECT, scans every queued tenant, with no INSERT rights and no RLS bypass flag. |
| Other application relations | No table/column/sequence access. | Startup checks effective grants and ownership, including PUBLIC and role memberships. Other databases, routines/SECURITY DEFINER paths, extension/trigger bodies and later privilege changes need separate review. |
| Operation identity | Trusted host configuration establishes tenant and receiver-owned system actor once per scope. | Envelope checks and original continuation/correlation rules remain consumer authorization. RLS does not authenticate tenants or recheck an initiating human's current membership. A credential holder can forge the mutable GUC. |

The command-specific outbox policies in the same migration preserve
[restricted global dispatch](sales-outbox-dispatch.md) while protecting new writes. Provisioning
either runtime login first is supported on fresh migrated storage; selected current binaries
recognize the reviewed queue policies. Unrecognized command/policy inventories reject. Startup
runs the library's
[deployed-policy verifier](../../../../src/Gloaming.Persistence/Gloaming.Persistence.EntityFrameworkCore.Postgres/README.md#verify-the-deployment)
against the selected workflow/inbox model. It certifies their RLS flags and exact tenant policy
expressions, and the login's role attributes, ownership and tenantless baseline; its probe needs
a writable endpoint and `TEMPORARY` on the database, which PostgreSQL grants to `PUBLIC` by
default. Sales also rejects any restrictive policy on those tables, because it deploys none. The
sample's one [login check](../../modules/Sales/Sales/RowSecurity/RuntimeLogin.cs) then compares
the grant inventory with the declared one, and the host checks the [outbox policies](SalesOutboxPolicies.cs):
command inventory and clause presence, including the exact read and global delivery expressions
as PostgreSQL renders them. They do not certify a replaced enqueue tenant predicate or every SQL
path; owners must review that deployed expression. Native
[PostgreSQL row security](https://www.postgresql.org/docs/18/ddl-rowsecurity.html),
[locking SELECT](https://www.postgresql.org/docs/18/sql-select.html#SQL-FOR-UPDATE-SHARE) and
[column grants](https://www.postgresql.org/docs/18/sql-grant.html) supply these boundaries.

## Evidence and remaining scope

Run the Wholesale integration suite. It covers both tenants, retained RabbitMQ replies,
restricted dispatcher/processor composition, exact context matching, raw/bulk writes,
atomic-participant failure, competing processes and shutdown/death recovery. Transaction-local
context is checked after commit/rollback while the same connection remains open.

This is an optional reservation-processor adoption. Other module/workflow/table coverage, tenant scheduling, production
role lifecycle, restricted broker intake, external poolers/failover, default rollout
remain separately selectable. **This adoption adds no reusable library mechanism.** Existing
transaction interception, persistence/messaging capabilities and native DI/EF/PostgreSQL suffice.

## Receipt generation and optional retention

Full inbox SELECT covers `receipt_id`; a column-restricted inspection or operator role must
name that column explicitly. Retry requires the observed ReceiptId and revision. The processor
role has no redrive or DELETE authority.

No automatic Sales cleanup is enabled. A consumer choosing to adopt
[processed-inbox cleanup](../../../../src/Gloaming.Messaging/docs/inbox-retention.md) separately
admits the exact subscription/producer, evidence cutoff and native maintenance credentials/
RLS policy. That policy must deliberately cover SELECT and DELETE of admitted processed work;
existing processor policies do not imply DELETE. Unprocessed/dead-lettered replies remain.
Deletion permits old replies to be received again; workflow/business operation identities
must supply any longer-lived idempotency required by the consumer.
