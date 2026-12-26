using Gloaming.Tenancy.Behaviour;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.Tenancy.EntityFrameworkCore.Tests;

// The model-only proofs with the model conventions of Npgsql and of SQL Server's EF provider. They
// build models and stop every save before EF opens a connection, so this suite starts no container.
public sealed class PostgresOwnershipTests() : OwnershipBehaviour(PostgreSqlDatabase.ModelOnly);

public sealed class PostgresStringOwnershipTests()
    : StringOwnershipBehaviour(PostgreSqlDatabase.ModelOnly);

public sealed class PostgresRelationalMappingTests()
    : RelationalMappingBehaviour(PostgreSqlDatabase.ModelOnly);

public sealed class PostgresUnsupportedMappingTests()
    : UnsupportedMappingBehaviour(PostgreSqlDatabase.ModelOnly);

public sealed class PostgresMappingBoundaryTests()
    : MappingBoundaryBehaviour(PostgreSqlDatabase.ModelOnly);

public sealed class SqlServerOwnershipTests() : OwnershipBehaviour(SqlServerDatabase.ModelOnly);

public sealed class SqlServerStringOwnershipTests()
    : StringOwnershipBehaviour(SqlServerDatabase.ModelOnly);

public sealed class SqlServerRelationalMappingTests()
    : RelationalMappingBehaviour(SqlServerDatabase.ModelOnly);

public sealed class SqlServerUnsupportedMappingTests()
    : UnsupportedMappingBehaviour(SqlServerDatabase.ModelOnly);

public sealed class SqlServerMappingBoundaryTests()
    : MappingBoundaryBehaviour(SqlServerDatabase.ModelOnly);
