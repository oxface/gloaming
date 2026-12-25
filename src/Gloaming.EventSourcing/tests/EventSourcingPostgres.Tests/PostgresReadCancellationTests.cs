using Gloaming.EventSourcing.TestSupport;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.EventSourcing.Postgres.Tests;

public sealed class PostgresReadCancellationTests(PostgreSqlFixture postgres)
    : ServerReadCancellationTests(new PostgreSqlDatabase(postgres));
