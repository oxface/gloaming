namespace Gloaming.Tests.Infrastructure;

// The driver's call that CancelledSqlConnection cancels. Transaction check is the query for
// @@TRANCOUNT, which precedes a transaction of the library's own.
public enum SqlClientCall
{
    TransactionCheck = 1,
    Scalar = 2,
    NonQuery = 3,
    Reader = 4,
    Read = 5,
    NextResult = 6,
    ReadNextResult = 7,
}
