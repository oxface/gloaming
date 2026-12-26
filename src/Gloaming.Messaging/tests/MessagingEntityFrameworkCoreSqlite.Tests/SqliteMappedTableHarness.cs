using System.Data.Common;
using Gloaming.EntityFrameworkCore.Sqlite;
using Gloaming.Messaging.EntityFrameworkCore.Sqlite;
using Gloaming.Messaging.MappingBehaviour;
using Gloaming.Messaging.Sqlite;
using Gloaming.Tests.Infrastructure;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Messaging.EntityFrameworkCoreSqlite.Tests;

internal sealed class SqliteMappedTableHarness(SqliteFixture sqlite)
    : MappedTableHarness(new SqliteDatabase(sqlite))
{
    public override string Schema => "main";

    public override IReadOnlyList<MappedDdl> Tables =>
        [
            new(
                MappedDdl.Outbox,
                SqliteMessagingSchema.CreateOutboxTableSql,
                SqliteMessagingModelBuilderExtensions.ConfigureSqliteOutboxTable,
                SqliteMessagingSchema.VerifyOutboxTableAsync
            ),
            new(
                MappedDdl.Inbox,
                SqliteMessagingSchema.CreateInboxTableSql,
                SqliteMessagingModelBuilderExtensions.ConfigureSqliteInboxTable,
                SqliteMessagingSchema.VerifyInboxTableAsync
            ),
            new(
                MappedDdl.DueIntents,
                SqliteMessagingSchema.CreateDueIntentTableSql,
                SqliteMessagingModelBuilderExtensions.ConfigureSqliteDueIntentTable,
                SqliteMessagingSchema.VerifyDueIntentTableAsync
            ),
            new(
                MappedDdl.Contributions,
                SqliteMessagingSchema.CreateContributionTablesSql,
                (model, sets, contributions) =>
                    model.ConfigureSqliteContributionTables(sets, contributions),
                SqliteMessagingSchema.VerifyContributionTablesAsync
            ),
            new(
                MappedDdl.RecurringIntents,
                SqliteMessagingSchema.CreateRecurringIntentTableSql,
                SqliteMessagingModelBuilderExtensions.ConfigureSqliteRecurringIntentTable,
                SqliteMessagingSchema.VerifyRecurringIntentTableAsync
            ),
            new(
                MappedDdl.Workflows,
                SqliteMessagingSchema.CreateWorkflowTableSql,
                SqliteMessagingModelBuilderExtensions.ConfigureSqliteWorkflowTable,
                SqliteMessagingSchema.VerifyWorkflowTableAsync
            ),
        ];

    // SQLite cuts no name.
    public override IReadOnlyList<string> TableNames =>
        ["Work \"in\" progress, it's [a] `n\u00e4me`", new string('w', 200)];

    // Another database than main, and a name that SQLite reserves.
    public override IReadOnlyList<StorageTable> RejectedTables =>
        [new("app", "work"), new(Schema, "SQLite_work")];

    protected override void Configure(DbContextOptionsBuilder options) =>
        options.UseSqliteStrictTables();

    // Each statement is a commit, and none of them has to survive the test.
    public override async Task<DbConnection> DatabaseAsync(CancellationToken cancellationToken)
    {
        var connection = await base.DatabaseAsync(cancellationToken);
        ((SqliteConnection)connection).Execute("PRAGMA synchronous = OFF");
        return connection;
    }

    public override Task<IReadOnlyList<string>> CatalogAsync(
        DbConnection connection,
        CancellationToken cancellationToken
    ) => Task.FromResult<IReadOnlyList<string>>(Catalog.Read((SqliteConnection)connection));
}
