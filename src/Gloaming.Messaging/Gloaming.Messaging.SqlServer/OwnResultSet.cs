using System.Data.Common;
using Gloaming.AdoNet.StorageAuthoring;

namespace Gloaming.Messaging.SqlServer;

// For a command that changes rows and selects its answer last. A trigger can return result sets of
// its own, which arrive before that answer, so the answer is the last set of the command. A name in
// its first column checks that: without the name the answer is missing, and no other set is taken
// for it.
internal static class OwnResultSet
{
    // The name of the first column, for the command's text.
    internal const string Marker = "gloaming_message_id";

    // The rows as the driver's values. Only the end of the command tells which set was the last, and a
    // trigger's set can have the name too, so the caller converts the values afterwards. Reading to
    // the end also throws the error that a trigger raises after a result set.
    internal static Task<IReadOnlyList<IReadOnlyList<object>>> ReadAsync(
        DbCommand command,
        CancellationToken cancellationToken
    ) => DriverRows.ReadLastSetAsync(command, Marker, cancellationToken);
}
