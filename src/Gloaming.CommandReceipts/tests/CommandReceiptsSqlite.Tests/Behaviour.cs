using Gloaming.CommandReceipts.Behaviour;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.CommandReceipts.Sqlite.Tests;

// Deferred is the hardest case: the store must take the write lock itself.
public sealed class SqliteReceiptBehaviour() : ReceiptBehaviour(new SqliteHarness(deferred: true));

public sealed class SqliteReceiptContentionBehaviour()
    : ReceiptContentionBehaviour(new SqliteHarness(deferred: true));

// The default IMMEDIATE transaction holds the write lock from BEGIN, as EF begins it, so a second
// attempt waits there and not in the store. Only an attempt beside another one can tell the
// difference, so only the contention class is derived again.
public sealed class SqliteImmediateReceiptContentionBehaviour()
    : ReceiptContentionBehaviour(new SqliteHarness(deferred: false));

public sealed class SqliteReceiptRegistrationBehaviour()
    : ReceiptRegistrationBehaviour(new SqliteHarness(deferred: true));

public sealed class SqliteReceiptTableBehaviour()
    : ReceiptTableBehaviour(new SqliteHarness(deferred: true));

public sealed class SqliteMappedTableTests(SqliteFixture sqlite)
    : MappedTableBehaviour(new SqliteMappedTableHarness(sqlite));

public sealed class SqliteReceiptDriverCallTests()
    : CancelledDriverCallBehaviour(SqliteHarness.Store, new CancelledSqlite());

// An acquisition's lock and read, a retention's insert, and a verification's BEGIN, its temporary
// table, and two reads of each table's description.
public sealed class SqliteReceiptStatementTests : CancelledStatementBehaviour
{
    private readonly SqliteHarness _harness;

    public SqliteReceiptStatementTests()
        : this(new SqliteHarness(deferred: true)) { }

    private SqliteReceiptStatementTests(SqliteHarness harness)
        : base(
            harness,
            new Dictionary<string, int>
            {
                ["acquire"] = 2,
                ["retain"] = 1,
                ["verify"] = 6,
            },
            begins: 1
        ) => _harness = harness;

    protected override async Task<FailingSession> OpenFailingAsync() =>
        await FailingSqliteSession.OpenAsync(_harness.ConnectionString(), Token);
}
