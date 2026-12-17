# Restricted Sales outbox dispatch

The optional `dispatch-sales` role publishes Sales workflow commands to RabbitMQ with a database
login limited to the Sales outbox. It runs the Gloaming PostgreSQL outbox dispatcher and outbox
worker for the `inventory.issue-stock`, `inventory.reserve-stock` and
`inventory.release-reservation` routes. Its [context](SalesOutboxDbContext.cs) maps nothing: it
opens the dispatch login's connection through EF and keys the dispatcher, which reads
`sales.outbox_messages` by its table identity. The role registers no business context, tenant
accessor, inbox worker or deadline poller. Delivery reads committed messages for every tenant,
so this login is not tenant-scoped. Business operations still establish their own tenant and
commit their messages.

## Setup and run

Run the module and queue [setup](README.md#run-the-executable) first. Provision the login with
a connection that owns `sales.outbox_messages` and can create roles; no broker is needed. On
storage without that table, setup fails without creating a schema or the login:

```sh
ConnectionStrings__SalesDispatchSetup='Host=localhost;Database=sales;Username=postgres;Password=***' \
ConnectionStrings__SalesDispatch='Host=localhost;Database=sales;Username=wholesale_sales_dispatch;Password=***' \
  dotnet run --project samples/Wholesale/Worker -- --role setup-sales-dispatch
```

Setup creates the login and its grants in one transaction, commits, then verifies the runtime
connection. An existing role name fails; setup never alters an existing role. Start the
dispatcher with only its runtime and broker connections:

```sh
ConnectionStrings__SalesDispatch='Host=localhost;Database=sales;Username=wholesale_sales_dispatch;Password=***' \
ConnectionStrings__RabbitMq='amqp://local:***@localhost:5672' \
QueuePrefix=wf1 \
  dotnet run --project samples/Wholesale/Worker -- --role dispatch-sales
```

The worker accepts only `ConnectionStrings__SalesDispatch` and `ConnectionStrings__RabbitMq`.
Startup fails on any other nonempty connection string, including the setup one, and on
`Parameters__postgres-password`, through the [credential guard](../../ServiceDefaults/HostCredentials.cs)
every restricted Wholesale host shares; other secret names are not detected. Startup then
verifies the login with the sample's one
[login check](../../modules/Sales/Sales/RowSecurity/RuntimeLogin.cs) and the outbox policies, and
passively checks that all five workflow queues exist. It creates no tables, queues or roles.

## Database grants

| Target | Allowed | Denied |
| --- | --- | --- |
| `sales.outbox_messages` | SELECT on all rows and columns, including every tenant's payloads. UPDATE on `lease_token`, `lease_until`, `attempts`, `available_at`, `dispatched_at`, `revision`, `failure_count`, `failures_since_redrive`, `last_failed_at`, `last_failure_code`, `dead_lettered_at`. | INSERT, DELETE, TRUNCATE, UPDATE of any other column, and grant options. |
| Other relations | Nothing. | Table, column and sequence access, including through PUBLIC. |
| Role attributes | LOGIN and `sales` schema USAGE. | Superuser, BYPASSRLS, CREATEDB, CREATEROLE, replication, role membership, ownership and CREATE on the database or any schema. |

[SalesDispatchDatabase](SalesDispatchDatabase.cs) checks these effective privileges at startup.
The outbox must have either no RLS or exactly the three
[reply policies](sales-inbox-rls.md#grants-and-policies), whose read policy shows every row to a
role with table-wide SELECT. A compromised dispatcher can still publish any readable payload and
change delivery state.

The dispatcher uses a ten-second lease and a one-second retry delay and registers no failure
policy. It claims only the `inventory.issue-stock`, `inventory.reserve-stock` and
`inventory.release-reservation` routes ([BrokerHost](BrokerHost.cs)); other Sales outbox rows stay
unclaimed, which `Reservations/Broker/SalesDispatchTests.Routes.cs` checks. See
[outbox recovery](../../../../src/Gloaming.Messaging/docs/outbox-recovery.md) for
failure accounting and [route selection](../../../../src/Gloaming.Messaging/docs/route-selection.md)
for the route filter.

## Backlog inspection

Inspect the backlog with the same runtime credential, without a broker or dispatch:

```sh
ConnectionStrings__SalesDispatch='Host=localhost;Database=sales;Username=wholesale_sales_dispatch;Password=***' \
  dotnet run --project samples/Wholesale/Worker -- --role inspect-sales-outbox
```

`inspect-sales-outbox` applies the same environment and login checks, then prints one JSON line
per dispatched route with `RouteKey` and its `Backlog` snapshot. It reads no payloads and claims
nothing. The [outbox observability contract](../../../../src/Gloaming.Messaging/docs/outbox-observability.md)
defines the snapshot.
