using System.Data.Common;

namespace Gloaming.Messaging.StorageBehaviour;

// One of a storage package's DDL texts, for one table or a pair, and the method that verifies the
// tables it creates.
public sealed record VerifiedDdl(
    string Role,
    int Tables,
    Func<IReadOnlyList<StorageTable>, string> Create,
    Func<DbConnection, IReadOnlyList<StorageTable>, CancellationToken, Task> Verify
)
{
    public static VerifiedDdl One(
        string role,
        Func<StorageTable, string> create,
        Func<DbConnection, StorageTable, CancellationToken, Task> verify
    ) =>
        new(
            role,
            1,
            tables => create(tables[0]),
            (connection, tables, token) => verify(connection, tables[0], token)
        );

    public static VerifiedDdl Pair(
        string role,
        Func<StorageTable, StorageTable, string> create,
        Func<DbConnection, StorageTable, StorageTable, CancellationToken, Task> verify
    ) =>
        new(
            role,
            2,
            tables => create(tables[0], tables[1]),
            (connection, tables, token) => verify(connection, tables[0], tables[1], token)
        );
}
