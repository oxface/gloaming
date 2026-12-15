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
[EF messaging hosting package](../../../src/Gloaming.Messaging/Gloaming.Messaging.EntityFrameworkCore.Hosting/README.md).
Long-running roles never migrate, seed or create queues; the explicit setup and seed roles do.

## Module operations

`--role inventory` runs one Inventory command or read and exits. It is a trusted local operator
entry point: OS and database access control who can run it and which Organization it selects.
It establishes that tenant and the `wholesale.operations` system actor, and needs only
`ConnectionStrings__Inventory` for an already migrated database.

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
exception, read the current version before repeating. An operator issue sends no stock-issue
reply; only inbox workflow commands do.
