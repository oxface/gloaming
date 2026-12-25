using System.Data.Common;
using Gloaming.Messaging.EntityFrameworkCore.SqlServer;
using Gloaming.Messaging.SqlServer;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Messaging.EntityFrameworkCoreSqlServer.IntegrationTests;

// One DDL text of SqlServerMessagingSchema, its mapping and its verification.
internal sealed record MappedDdl(
    string Role,
    Func<StorageTable, string> Text,
    Action<ModelBuilder, StorageTable> Map,
    Func<DbConnection, StorageTable, CancellationToken, Task> Verify
)
{
    internal static IReadOnlyList<MappedDdl> All { get; } =
    [
        new(
            "outbox",
            SqlServerMessagingSchema.CreateOutboxTableSql,
            (model, table) => model.ConfigureSqlServerOutboxTable(table),
            SqlServerMessagingSchema.VerifyOutboxTableAsync
        ),
        new(
            "inbox",
            SqlServerMessagingSchema.CreateInboxTableSql,
            (model, table) => model.ConfigureSqlServerInboxTable(table),
            SqlServerMessagingSchema.VerifyInboxTableAsync
        ),
        new(
            "workflows",
            SqlServerMessagingSchema.CreateWorkflowTableSql,
            (model, table) => model.ConfigureSqlServerWorkflowTable(table),
            SqlServerMessagingSchema.VerifyWorkflowTableAsync
        ),
    ];

    internal static MappedDdl Of(string role) => All.Single(ddl => ddl.Role == role);
}
