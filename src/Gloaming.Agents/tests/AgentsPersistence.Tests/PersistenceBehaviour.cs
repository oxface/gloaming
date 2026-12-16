using Gloaming.Agents.TestSupport;
using Gloaming.Tests.Infrastructure;

// Share the container, while each test creates its own database.
[assembly: AssemblyFixture(typeof(PostgreSqlFixture))]

namespace Gloaming.Agents.Persistence.Tests;

public sealed class PostgresPersistenceTests(PostgreSqlFixture postgres)
    : PersistenceTests(new PostgreSqlDatabase(postgres));
