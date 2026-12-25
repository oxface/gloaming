using Gloaming.Tenancy.Behaviour;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.Tenancy.EntityFrameworkCore.Tests;

// The model-only proofs with Npgsql's model conventions. They build models and stop every save
// before EF opens a connection, so this suite starts no PostgreSQL container.
public sealed class PostgresOwnershipTests() : OwnershipBehaviour(PostgreSqlDatabase.ModelOnly);

public sealed class PostgresStringOwnershipTests()
    : StringOwnershipBehaviour(PostgreSqlDatabase.ModelOnly);

public sealed class PostgresRelationalMappingTests()
    : RelationalMappingBehaviour(PostgreSqlDatabase.ModelOnly);

public sealed class PostgresUnsupportedMappingTests()
    : UnsupportedMappingBehaviour(PostgreSqlDatabase.ModelOnly);

public sealed class PostgresMappingBoundaryTests()
    : MappingBoundaryBehaviour(PostgreSqlDatabase.ModelOnly);
