using Gloaming.EventSourcing.TestSupport;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.EventSourcing.Postgres.Tests;

public sealed class PostgresRegenerationCancellationTests(PostgreSqlFixture postgres)
    : ServerRegenerationCancellationTests(new PostgreSqlDatabase(postgres));
