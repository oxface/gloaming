# Wholesale worker

The Worker is the sample's single executable for durable workflows, finite Inventory operations
and stock maintenance. Its arguments select one mode:

| Mode | Selected by | Guide |
| --- | --- | --- |
| Workflows over RabbitMQ | `--transport broker`, the default | [Broker roles](Broker/README.md) |
| Reservation workflow without a broker | `--transport local` | [Local roles](Local/README.md) |
| Inventory operator commands | `--role inventory` | [Module operations](#module-operations) |
| Stock-position regeneration | `--regenerate-stock` as the first argument | [Regeneration](Maintenance/stock-regeneration.md) |

```bash
dotnet run --project samples/Wholesale/Worker -- --transport broker --role run
dotnet run --project samples/Wholesale/Worker -- --transport local --role run
```

Choose one transport for a pair of Sales and Inventory databases: both transports relay the same
reservation routes from the Sales outbox. Outbox and inbox workers come from the
[messaging hosting package](../../../src/Gloaming.Messaging/Gloaming.Messaging.Hosting/README.md),
with the EF adapter's connection and transaction bodies for each module context.
Long-running roles never migrate, seed or create queues; the explicit setup and seed roles do.

## Logins

Every runtime role refuses a superuser or table-owner login. Only the finite `--role setup` of
either transport holds the Sales and Inventory owners' connections (`ConnectionStrings__SalesSetup`,
`ConnectionStrings__InventorySetup`). It migrates and creates the worker's two restricted logins,
the ones that `ConnectionStrings__Sales` and `ConnectionStrings__Inventory` name, from
[one declaration](WorkerLogins.cs) through the sample's shared
[login helper](../modules/Sales/Sales/RowSecurity/RuntimeLogin.cs). The owner needs role-creation
authority, and the logins must not exist yet. Every other workflow role, the
Inventory operations and stock regeneration take only those logins (broker roles may add
`ConnectionStrings__RabbitMq`). The [credential guard](../ServiceDefaults/HostCredentials.cs)
refuses any other connection string and the PostgreSQL administrator password, and each login's
grants are verified before any business work.

The `run` role of either transport also [compares both modules' Messaging tables and the Sales command
receipts](WorkerStorage.cs) with the DDL text of the Gloaming version it runs on, by
[one call per module](../../../src/Gloaming.StorageVerification/README.md), and stops when a table
differs. Both logins need the `TEMPORARY` privilege on their database for this, which PostgreSQL
grants to every role by default.

The workflow operator roles (`seed`, `retry-compensation`, the broker's `reserve-order` and
`read-order`, and the local `start` and `read`) serve one Organization: the `Organization` setting,
or the first [admitted Organization](../modules/Access/README.md#admitted-organizations) without it.
One that is not admitted makes them exit nonzero before they open a database connection. They
register Sales [with row security](../modules/Sales/README.md#row-security), so they also work where
the API's HTTP policies are applied. The cross-Organization `run` role sets no tenant.

## Module operations

`--role inventory` runs one Inventory command or read and exits. It is a trusted local operator
entry point: OS and database access control who can run it and which Organization it selects.
It establishes that tenant and the `wholesale.operations` system actor, and needs only
`ConnectionStrings__Inventory`, the worker's restricted Inventory [login](#logins).

```bash
dotnet run --project samples/Wholesale/Worker -- --role inventory --Organization wholesale-alpha --Operation open --Input /absolute/path/open-stock.json
dotnet run --project samples/Wholesale/Worker -- --role inventory --Organization wholesale-alpha --Operation receive --Input /absolute/path/receipt.json
dotnet run --project samples/Wholesale/Worker -- --role inventory --Organization wholesale-alpha --Operation issue --Input /absolute/path/issue.json
dotnet run --project samples/Wholesale/Worker -- --role inventory --Organization wholesale-alpha --Operation read --Id 8c6e282e-d9ec-455a-8fab-d114c176a7cd
```

Example `open` input; the caller chooses every identity:

```json
{"id":"8c6e282e-d9ec-455a-8fab-d114c176a7cd","stockItemId":"d1f4fcb9-7680-42df-84c8-873eab3accb3","stockingLocationId":"83614faa-6cdb-4dc2-b55a-f12bf9892c67","baseUnitCode":"EA"}
```

`receive` and `issue` inputs use `id`, `expectedVersion` and a `receipts` or `issues` array of
entries with `quantity`; receipts may add `deliveryReference`. See the
[Inventory command Contracts](../modules/Inventory/Inventory.Contracts/IStockPositionCommands.cs).

Each write commits in its own Inventory transaction and prints JSON with `committed`, `outcome`
and `result`. Exit code 0 means the write committed or the read found its target; 2 means a
business rejection, which saves nothing, or a missing read target. After a provider or commit
exception, read the current version before repeating. An operator command sends no reply; only
inbox workflow commands do.
