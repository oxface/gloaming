# Native typed JSON ownership consumer

[JsonDocumentsContext](JsonDocumentsContext.cs) is an independent consumer with three JSON
columns on one ordinary tenant-owned entity. It uses init-only records, private parameterless
constructors for complex-containing records, `List<T>` declarations, optional nested selections,
two nested complex collections, a root collection and explicit nullable string-enum conversion.
Collection initializers are empty; row creation explicitly supplies initial defaults.

Its save coordinator runs the registered tenant guard on every save. The
[provider tests](../../Behaviour/JsonOwnershipBehaviour.cs) exercise replacement and in-place
JSON-only edits after reload, owner/key mutations, foreign tracked writes, forged detached IDs,
filter composition, deletes and rollback. The [model tests](../../Behaviour/UnsupportedMappingBehaviour.cs)
retain inheritance/split/owned rejection and allow inline values beside JSON. The
[ownership contract](../../../Gloaming.Tenancy.EntityFrameworkCore/README.md#native-json-value-setup-and-compatibility)
describes native constructor and read-only-collection limitations. The [RLS tests](../../TenancyPostgres.Tests/JsonRowSecurityTests.cs)
exercise nested JSON edits with restricted credentials, deployed policies and both native save paths.

```sh
dotnet test --project src/Gloaming.Tenancy/tests/TenancyEntityFrameworkCore.Tests/TenancyEntityFrameworkCore.Tests.csproj
dotnet test --project src/Gloaming.Tenancy/tests/TenancyOwnershipPostgres.Tests/TenancyOwnershipPostgres.Tests.csproj
dotnet test --project src/Gloaming.Tenancy/tests/TenancySqlite.Tests/TenancySqlite.Tests.csproj
dotnet test --project src/Gloaming.Tenancy/tests/TenancySqlServer.IntegrationTests/TenancySqlServer.IntegrationTests.csproj
dotnet test --project src/Gloaming.Tenancy/tests/TenancyPostgres.Tests/TenancyPostgres.Tests.csproj
```

The provider and model tests run on PostgreSQL 18.6, SQL Server 2022 and SQLite; each database
maps the JSON columns with its EF provider's default. The PostgreSQL and SQL Server suites
create/remove their own containers and SQLite uses temporary files. No developer data is used.
`EnsureCreated` is explicit disposable proof setup; applications
own production migrations and preservation of existing data. No production DTOs or schemas are imported.
