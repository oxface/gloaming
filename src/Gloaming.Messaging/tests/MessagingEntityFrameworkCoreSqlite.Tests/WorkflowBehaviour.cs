using Gloaming.Messaging.Sqlite;
using Gloaming.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

// The workflow suite's database files; the storage suite creates its own.
[assembly: AssemblyFixture(typeof(SqliteFixture))]

namespace Gloaming.Messaging.EntityFrameworkCoreSqlite.Tests;

// The provided tables live in the connection's main database, beside the workflow table, whose
// schema EF's SQLite provider ignores.
public sealed class SqliteWorkflowBehaviour(SqliteFixture sqlite)
    : WorkflowBehaviour.WorkflowBehaviour(new SqliteDatabase(sqlite), "main")
{
    protected override string MessagingTablesSql =>
        SqliteMessagingSchema.CreateOutboxTableSql(Outbox)
        + SqliteMessagingSchema.CreateInboxTableSql(Inbox);

    protected override IOutbox<TStore> CreateOutbox<TStore>() => new SqliteOutbox<TStore>(Outbox);

    protected override IServiceCollection AddMessaging<TStore>(IServiceCollection services) =>
        services
            .AddSqliteOutbox<TStore>(Outbox)
            .AddSqliteInbox<TStore>(Inbox)
            .AddSqliteInboxProcessor<TStore>(Inbox, new(TimeSpan.FromMilliseconds(1)));
}
