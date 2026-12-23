# Sales reservation replies under RLS

The optional `process-sales-replies` role processes reservation outcomes already retained in the
Sales inbox. It runs the Gloaming inbox worker with a restricted PostgreSQL login under
row-level security (RLS). It opens no RabbitMQ connection: broker intake in the `run` role
retains the replies, and `run` keeps its own processor for them, without row security.

Each process serves one admitted Organization; start one or more processes per Organization.
[SalesReplyProcessing](SalesReplyProcessing.cs) gives every scope that tenant and the
`sales.reservation-worker` system actor. `AddSalesReservationReplyDatabase` selects RLS on
`workflow_instances` and `inbox_messages`, and the library's `.UseRls()` interceptor sets
`app.tenant_key` in each transaction. The [reply model](../../modules/Sales/Sales/SalesReservationReplyDatabase.cs)
maps the inbox's tenant column read-only, excluded from migrations, so policy deployment can
identify the table. The processor itself uses SQL on the transaction the worker opened through
EF. See
[PostgreSQL row security](../../../../src/Gloaming.Persistence/Gloaming.Persistence.EntityFrameworkCore.Postgres/README.md).
Failure accounting follows [inbox recovery](../../../../src/Gloaming.Messaging/docs/inbox-recovery.md);
the host registers no stop policy or operator recovery.

## Setup and run

Run the module and queue [setup](README.md#run-the-executable) first. Provision the login with a
connection that owns the three Sales tables below and can create roles; no broker is needed. On
storage without those tables, setup fails without creating a schema or the login:

```sh
ConnectionStrings__SalesRepliesSetup='Host=localhost;Database=sales;Username=postgres;Password=***' \
ConnectionStrings__SalesReplies='Host=localhost;Database=sales;Username=wholesale_sales_replies;Password=***' \
  dotnet run --project samples/Wholesale/Worker -- --role setup-sales-replies
```

Setup applies the workflow and inbox tenant policies from the reply model, then the outbox
policies from the [reply policy migration](../../modules/Sales/Sales/RowSecurity/ReplyPolicies/20261211033837_EnableReplyPolicies.cs),
which records its history in `sales."__EFReplyPolicyMigrationsHistory"`. It then creates the
login and its grants in one transaction and verifies them over the runtime connection. An
existing role name fails; setup never alters an existing role or reconciles grants.

```sh
ConnectionStrings__SalesReplies='Host=localhost;Database=sales;Username=wholesale_sales_replies;Password=***' \
AdmittedOrganizations__0=wholesale-alpha AdmittedOrganizations__1=wholesale-beta \
Organization=wholesale-alpha \
  dotnet run --project samples/Wholesale/Worker -- --role process-sales-replies
```

`Organization` is required and must exactly match an
[admitted Organization](../../modules/Access/README.md#admitted-organizations); otherwise startup
fails before opening a database connection. So does any other nonempty connection string,
including the setup and broker ones, and `Parameters__postgres-password`, through the
[credential guard](../../ServiceDefaults/HostCredentials.cs) every restricted Wholesale host
shares. Other secret names are not detected.

The combined `run` role runs on the worker's restricted Sales login without `.UseRls()`, because it
serves every admitted Organization. Once the reply policies are applied it sees no Sales workflow
or inbox rows and its workflow and outbox writes fail, so run it only against Sales storage
without them. The Sales operator roles keep working: `AddSalesOperatorDatabase` sets
`app.tenant_key` on every transaction and on each connection EF opens for a read outside one.

## Grants and policies

| Table | Runtime grants | Row security |
| --- | --- | --- |
| `workflow_instances` | SELECT, UPDATE | Tenant policy from the reply model. |
| `inbox_messages` | SELECT; UPDATE on `processed_at`, `available_at`, `revision`, `failure_count`, `failures_since_redrive`, `last_failed_at`, `last_failure_code`, `dead_lettered_at` | Tenant policy from the reply model. |
| `outbox_messages` | INSERT; SELECT on `message_id`, `queued_at`, `available_at`, `revision`, `failure_count`, `failures_since_redrive`, `redrive_count` | INSERT must match the tenant. A role without table-wide SELECT sees only its tenant's rows. UPDATE is not restricted by tenant, for [dispatch](sales-outbox-dispatch.md). |

Enqueue inserts outbox rows with SQL and reads nothing back, so it needs only the INSERT grant.
The outbox column SELECT grants above serve no worker code; they only show that the read policy
confines such a role to its tenant's rows. The login has no
outbox payload SELECT, delivery UPDATE, DELETE or
access to other relations. At startup, [SalesReplyDatabase](SalesReplyDatabase.cs) runs the
library's [deployed-policy verifier](../../../../src/Gloaming.Persistence/Gloaming.Persistence.EntityFrameworkCore.Postgres/README.md#verify-the-deployment)
for the workflow and inbox tables and rejects any restrictive policy on them. The sample's one
[login check](../../modules/Sales/Sales/RowSecurity/RuntimeLogin.cs) then compares the login's
grants with the declared ones, and the host checks the three outbox policies, including the exact
read expression. RLS does not authenticate tenants: a credential holder can set `app.tenant_key`
directly.
