using System.Data.Common;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Messaging.MappingBehaviour;

// One DDL text of a storage package, its mapping and its verification. A text that creates two
// tables uses both names.
public sealed record MappedDdl(
    string Role,
    Func<StorageTable, StorageTable, string> Text,
    Action<ModelBuilder, StorageTable, StorageTable> Map,
    Func<DbConnection, StorageTable, StorageTable, CancellationToken, Task> Verify
)
{
    public const string Outbox = "outbox";
    public const string Inbox = "inbox";
    public const string DueIntents = "due intents";
    public const string Contributions = "contributions";
    public const string RecurringIntents = "recurring intents";
    public const string Workflows = "workflows";

    // For a text that creates one table.
    public MappedDdl(
        string role,
        Func<StorageTable, string> text,
        Func<ModelBuilder, StorageTable, ModelBuilder> map,
        Func<DbConnection, StorageTable, CancellationToken, Task> verify
    )
        : this(
            role,
            (table, _) => text(table),
            (model, table, _) => map(model, table),
            (connection, table, _, token) => verify(connection, table, token)
        ) { }

    // A failure of one role names it.
    public override string ToString() => Role;
}
