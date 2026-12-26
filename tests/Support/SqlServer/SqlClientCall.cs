namespace Gloaming.Tests.Infrastructure;

// The driver's call that CancelledSqlConnection cancels. Transaction check is the query for
// @@TRANCOUNT, which precedes a transaction of the library's own.
public enum SqlClientCall
{
    TransactionCheck,
    Scalar,
    NonQuery,
    Reader,
    Read,
    NextResult,
    ReadNextResult,
}
