using Gloaming.Tenancy.Behaviour;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.Tenancy.OwnershipPostgres.Tests;

public sealed class PostgresGuidOwnershipTests(PostgreSqlFixture postgres)
    : GuidOwnershipBehaviour(new PostgreSqlDatabase(postgres));

public sealed class PostgresJsonOwnershipTests(PostgreSqlFixture postgres)
    : JsonOwnershipBehaviour(new PostgreSqlDatabase(postgres));

public sealed class PostgresRelationalOwnershipTests(PostgreSqlFixture postgres)
    : RelationalOwnershipBehaviour(new PostgreSqlDatabase(postgres));

public sealed class PostgresTextOwnerCollationTests(PostgreSqlFixture postgres)
    : TextOwnerCollationBehaviour(new PostgreSqlDatabase(postgres));
