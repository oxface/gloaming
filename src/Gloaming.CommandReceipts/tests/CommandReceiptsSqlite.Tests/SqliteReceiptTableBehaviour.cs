using Gloaming.CommandReceipts.TestSupport;

namespace Gloaming.CommandReceipts.Sqlite.Tests;

public sealed class SqliteReceiptTableBehaviour()
    : ReceiptTableBehaviour(new SqliteHarness(deferred: true));
