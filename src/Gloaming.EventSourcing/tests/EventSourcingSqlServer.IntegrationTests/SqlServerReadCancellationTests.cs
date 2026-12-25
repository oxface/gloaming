using Gloaming.EventSourcing.EventStoreBehaviour;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.EventSourcing.SqlServer.IntegrationTests;

public sealed class SqlServerReadCancellationTests(SqlServerFixture sqlServer)
    : ServerReadCancellationBehaviour(new SqlServerDatabase(sqlServer))
{
    // A save that waits for a row reports OperationCanceledException by itself, because SqlClient has
    // returned the reader by then. One that waits for the table fails with DbUpdateException.
    [Fact]
    public Task Rebuild_CancelledWhileItsSaveWaitsForTheTable_ThrowsTheCallersCancellation() =>
        CancelWhileItWaitsAsync(
            "rebuild",
            new SqlServerDatabase(sqlServer).LockTableSql("ledger", "event_streams"),
            beforeCommand: "UPDATE"
        );
}
