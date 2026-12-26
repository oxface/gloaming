using Gloaming.Messaging.MappingBehaviour;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.Messaging.EntityFrameworkCorePostgres.Tests;

public sealed class MappedTableTests(PostgreSqlFixture postgres)
    : MappedTableBehaviour(new PostgresMappedTableHarness(postgres));
