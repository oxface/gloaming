namespace Gloaming.EventSourcing.TestSupport;

// Where a TransactionFaults interceptor fails. Saved is the last point before the commit, NotCommitted
// comes before the driver's commit, and Committed after the database applied it.
public enum FaultPoint
{
    Begun = 1,
    Read = 2,
    Saving = 3,
    Saved = 4,
    NotCommitted = 5,
    Committed = 6,
}
