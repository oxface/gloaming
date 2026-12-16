using System.Data.Common;

namespace Gloaming.Samples.Wholesale.Sales;

// Npgsql 11 reports a serialization failure (40001) or deadlock (40P01) during SaveChanges as a
// DbUpdateConcurrencyException. Neither means the caller's version was stale, so Sales treats
// both as ordinary faults; retrying them is the host's choice.
public static class DatabaseFaults
{
    public static bool IsSerializationFailureOrDeadlock(Exception failure)
    {
        ArgumentNullException.ThrowIfNull(failure);

        for (Exception? inner = failure; inner is not null; inner = inner.InnerException)
        {
            if (inner is DbException { SqlState: "40001" or "40P01" })
                return true;
        }

        return false;
    }
}
