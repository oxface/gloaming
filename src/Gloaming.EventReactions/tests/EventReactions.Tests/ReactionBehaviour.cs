using Gloaming.EventReactions.TestSupport;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.EventReactions.Tests;

public sealed class PostgresSaveTests(PostgreSqlFixture postgres)
    : SaveTests(new PostgreSqlDatabase(postgres));

public sealed class PostgresEventOrderingTests(PostgreSqlFixture postgres)
    : EventOrderingTests(new PostgreSqlDatabase(postgres));

public sealed class PostgresAdHocSourceTests(PostgreSqlFixture postgres)
    : AdHocSourceTests(new PostgreSqlDatabase(postgres));

public sealed class PostgresRegistrationTests(PostgreSqlFixture postgres)
    : RegistrationTests(new PostgreSqlDatabase(postgres));
