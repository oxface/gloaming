using System.Data.Common;

namespace Gloaming.Samples.Wholesale.Access;

// Npgsql 11 reports a serialization failure (40001) or deadlock (40P01) during SaveChanges as a
// DbUpdateConcurrencyException. Neither means the expected revision was stale, so Access treats
// both as ordinary faults; retrying them is the host's choice.
internal static class DatabaseFaults
{
    internal static bool IsSerializationFailureOrDeadlock(Exception failure)
    {
        for (Exception? inner = failure; inner is not null; inner = inner.InnerException)
        {
            if (inner is DbException { SqlState: "40001" or "40P01" })
                return true;
        }

        return false;
    }
}
