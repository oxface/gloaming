using Gloaming.CommandReceipts.Behaviour;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.CommandReceipts.EntityFrameworkCoreSqlite.Tests;

public sealed class SqliteMappedTableTests(SqliteFixture sqlite)
    : MappedTableBehaviour(new SqliteHarness(sqlite));
