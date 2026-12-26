using Gloaming.CommandReceipts.Behaviour;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.CommandReceipts.Sqlite.Tests;

// Deferred is the hardest case: the store must take the write lock itself.
public sealed class SqliteReceiptBehaviour() : ReceiptBehaviour(new SqliteHarness(deferred: true));

// The default IMMEDIATE transaction holds the write lock from BEGIN, as EF begins it.
public sealed class SqliteImmediateReceiptBehaviour()
    : ReceiptBehaviour(new SqliteHarness(deferred: false));

public sealed class SqliteReceiptRegistrationBehaviour()
    : ReceiptRegistrationBehaviour(new SqliteHarness(deferred: true));

public sealed class SqliteReceiptTableBehaviour()
    : ReceiptTableBehaviour(new SqliteHarness(deferred: true));

public sealed class SqliteMappedTableTests(SqliteFixture sqlite)
    : MappedTableBehaviour(new SqliteMappedTableHarness(sqlite));
