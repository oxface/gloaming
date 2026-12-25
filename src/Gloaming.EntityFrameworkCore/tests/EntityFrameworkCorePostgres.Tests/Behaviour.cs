using Gloaming.EntityFrameworkCore.Behaviour;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.EntityFrameworkCore.Postgres.Tests;

public sealed class PostgresDatabaseBehaviourTests(PostgreSqlFixture postgres)
    : DatabaseBehaviour(new PostgreSqlDatabase(postgres));

public sealed class PostgresCallerTransactionTests(PostgreSqlFixture postgres)
    : CallerTransactionBehaviour(new PostgreSqlDatabase(postgres));
