# Gloaming.Auditing

Explicitly stage consumer-selected audit envelopes in the owning native EF transaction.
[The EF package](Gloaming.Auditing.EntityFrameworkCore/README.md) contains the complete
public surface, setup and obligations. [The transactional contract](docs/transactional-audit.md)
covers lifecycle and deferred capabilities.

`Gloaming.Auditing.EntityFrameworkCore` depends on existing
ActorIdentity values, shared EF save coordination, `Gloaming.Json` details and text admission and native
EF Relational. It needs no
Tenancy, Persistence, Events, EventSourcing, Messaging, web, transport, hosting or provider package. Native DI remains
consumer setup; no registration abstraction or unused DI package is added.

Use `ConfigureAudit` in the owning DbContext and select the native provider mapping, for
example `audit.Property(row => row.Details).HasColumnType("jsonb")` with PostgreSQL, or a text
column with a value converter on SQL Server and SQLite
([database support](../../docs/compatibility.md#database-support)). The
relational mapping includes the tenant/type/item/time/ID timeline index by default.
Ownership and native index customization remain consumer configuration.

Executable consumers are the Wholesale Sales profile mutation and Inventory inbox stock
issue. One behaviour suite in [`tests/TestSupport`](tests/TestSupport) adopts the same interface in
an ordinary tenantless EF context with custom mapping, and runs on PostgreSQL, SQL Server and
SQLite. Run them from the repository root:

```bash
dotnet test --project src/Gloaming.Auditing/tests/AuditingPostgres.Tests/AuditingPostgres.Tests.csproj
dotnet test --project src/Gloaming.Auditing/tests/AuditingSqlite.Tests/AuditingSqlite.Tests.csproj
dotnet test --project src/Gloaming.Auditing/tests/AuditingSqlServer.IntegrationTests/AuditingSqlServer.IntegrationTests.csproj
```

PostgreSQL, SQL Server and SQLite are the exercised providers; the
[database support table](../../docs/compatibility.md#database-support) lists each database's
limits. Classification, authorization, required-audit
selection, disclosure, query visibility and retention remain consumer-owned.

The sample's scoped `SalesAudit` and `InventoryAudit` wrappers capture actor/tenant from the
established accessors, generate the entry ID, sample the clock and classify the minimal
business payload. Named V1 payload records keep their schema constants beside their fields;
business callers supply only the accepted change. The audit envelope has no
correlation, causation or trace fields; diagnostic telemetry and messaging metadata remain
separate. The explicit library envelope is usable independently of the sample conventions.
