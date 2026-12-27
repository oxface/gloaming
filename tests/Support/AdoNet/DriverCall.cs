namespace Gloaming.Tests.Infrastructure;

// The driver's call that CancelledConnection cancels. The transaction check is SQL Server's query for
// @@TRANCOUNT, which precedes a transaction of the library's own. The close is a reader's: it receives
// what the server still sends after the last row.
public enum DriverCall
{
    TransactionCheck = 1,
    Scalar = 2,
    NonQuery = 3,
    Reader = 4,
    Read = 5,
    NextResult = 6,
    ReadNextResult = 7,
    Savepoint = 8,
    Close = 9,
}
