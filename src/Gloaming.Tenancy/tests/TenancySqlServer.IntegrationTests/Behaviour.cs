using Gloaming.Tenancy.Behaviour;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.Tenancy.SqlServer.IntegrationTests;

public sealed class SqlServerGuidOwnershipTests(SqlServerFixture sqlServer)
    : GuidOwnershipBehaviour(new SqlServerDatabase(sqlServer));

public sealed class SqlServerJsonOwnershipTests(SqlServerFixture sqlServer)
    : JsonOwnershipBehaviour(new SqlServerDatabase(sqlServer));

public sealed class SqlServerRelationalOwnershipTests(SqlServerFixture sqlServer)
    : RelationalOwnershipBehaviour(new SqlServerDatabase(sqlServer));

public sealed class SqlServerTextOwnerCollationTests(SqlServerFixture sqlServer)
    : TextOwnerCollationBehaviour(new SqlServerDatabase(sqlServer));

public sealed class SqlServerOwnershipTests(SqlServerFixture sqlServer)
    : OwnershipBehaviour(new SqlServerDatabase(sqlServer));

public sealed class SqlServerStringOwnershipTests(SqlServerFixture sqlServer)
    : StringOwnershipBehaviour(new SqlServerDatabase(sqlServer));

public sealed class SqlServerRelationalMappingTests(SqlServerFixture sqlServer)
    : RelationalMappingBehaviour(new SqlServerDatabase(sqlServer));

public sealed class SqlServerUnsupportedMappingTests(SqlServerFixture sqlServer)
    : UnsupportedMappingBehaviour(new SqlServerDatabase(sqlServer));

public sealed class SqlServerMappingBoundaryTests(SqlServerFixture sqlServer)
    : MappingBoundaryBehaviour(new SqlServerDatabase(sqlServer));
