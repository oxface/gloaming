using Gloaming.CommandReceipts.TestSupport;

namespace Gloaming.CommandReceipts.Sqlite.Tests;

public sealed class SqliteReceiptRegistrationBehaviour()
    : ReceiptRegistrationBehaviour(new SqliteHarness(deferred: true));
