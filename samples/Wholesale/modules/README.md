# Wholesale modules

Access, Sales and Inventory are the sample's application modules. Each module has an
implementation project, a Contracts project, its own PostgreSQL schema and its own migration
history. The modules, their Contracts and their business rules belong to the sample; Gloaming
does not prescribe them.

| Module | Owns | Schema |
| --- | --- | --- |
| [Access](Access/README.md) | Users, external identity links, Organizations, memberships and membership administration. | Global `access`, read before a tenant is selected. |
| [Sales](Sales/README.md) | Customer profiles, private draft orders, order allowances and compensating reservations. | Tenant-owned `sales`. |
| [Inventory](#inventory) | The stock availability catalog and event-sourced stock positions with receipts, issues and reservations. | Tenant-owned `inventory`. |

## Boundaries

An implementation references its own Contracts and peer Contracts, never a peer implementation
or a host. Contracts carry plain business values without EF, HTTP or Gloaming context types.
Sales.Contracts references Inventory.Contracts. Sales and Inventory reference Access.Contracts
for the deployment's [admitted Organizations](Access/README.md#admitted-organizations).
[Architecture tests](../../../tests/Architecture.Tests/SampleModuleBoundaryTests.cs) check
these rules.

The [API composition](../Api/DemoComposition.cs) registers module services explicitly, and
[endpoints](../Api/Endpoints/OrganizationEndpoints.cs) call Contracts. Hosts apply migrations
and seed demo data only in their explicit setup modes.

Business endpoints and the HTTP identity and admission bridges call Contracts only. Host
composition, native migration tooling and finite setup may use the modules' public `DbContext`
types and configuration, which keeps registration, saves and transactions explicit without a
custom persistence facade. Inventory stores the admitted Organization key without a database
foreign key into Access. These boundaries are sample policy: they change no Gloaming library and
do not stop privileged EF or raw SQL access.

## Inventory

The stock availability catalog is static demo data: only the demo seed writes it, and the public
catalog and the Sales SKU check read it. It is not connected to the event-sourced stock positions,
so receiving, reserving or issuing stock never changes a catalog quantity.

The stock positions show the event-sourcing libraries:

- `StockPositionAggregate` derives from the
  [aggregate base](../../../src/Gloaming.EventSourcing/Gloaming.EventSourcing/README.md).
  Quantity and stock rules stay in Inventory.
- Opening, receipts and issues go through the
  [EF event store](../../../src/Gloaming.EventSourcing/Gloaming.EventSourcing.EntityFrameworkCore/README.md)
  with required inline stock-position state. The caller owns the transaction, save and commit.
  Run them through the [Inventory operator commands](../Worker/README.md#module-operations).
- The module's internal history reader returns current, at-version and as-of stock positions. See the
  [event persistence tests](../IntegrationTests/EventPersistence/HistoryReadTests.cs).
- Ordinary commands do not repair inline state. The
  [regeneration command](../Worker/Maintenance/stock-regeneration.md) repairs one stock position.
- The [reservation inbox handler](Inventory/Inventory/Reservations/StockReservationHandler.cs)
  admits commands from Sales for admitted Organizations, then reserves or releases stock. It
  enqueues the outcome, including a business refusal, in the same transaction. See the
  [inbox contract](../../../src/Gloaming.Messaging/docs/inbox.md).

Sales and Inventory expose the identities of their inbox, outbox and, in Sales, workflow tables as
`StorageTable` properties on `SalesDbContext` and `InventoryDbContext`. Their module migrations create the tables from the
[PostgreSQL storage DDL](../../../src/Gloaming.Messaging/Gloaming.Messaging.Postgres/README.md#tables),
not from EF entity mappings.

## Cross-module work

[Broker workers](../Worker/Broker/README.md) and [local workers](../Worker/Local/README.md) run
the same Sales and Inventory reservation policy through Contracts, with a separate native commit
in each module. Compensation and operator retry are Sales policy.
