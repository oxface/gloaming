using Gloaming.Tenancy.Behaviour;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.Tenancy.SqlServer.IntegrationTests;

// The classes that open no database run in TenancyEntityFrameworkCore.Tests, without a container.
public sealed class SqlServerGuidOwnershipTests(SqlServerFixture sqlServer)
    : GuidOwnershipBehaviour(new SqlServerDatabase(sqlServer));

public sealed class SqlServerJsonOwnershipTests(SqlServerFixture sqlServer)
    : JsonOwnershipBehaviour(new SqlServerDatabase(sqlServer));

public sealed class SqlServerRelationalOwnershipTests(SqlServerFixture sqlServer)
    : RelationalOwnershipBehaviour(new SqlServerDatabase(sqlServer));
