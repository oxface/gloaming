using System.Reflection;
using Gloaming.Messaging.StorageBehaviour;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Messaging.Sqlite.Tests;

// The registration methods of the SQLite package.
internal sealed class SqliteRegistrations : StorageRegistrations
{
    public override Assembly Package => typeof(SqliteMessagingSchema).Assembly;

    protected override string Schema => "main";

    public override IReadOnlyList<StorageTable?> InvalidTables { get; } = [null];

    public override StorageTable Respelled(StorageTable table) =>
        new(table.Schema.ToUpperInvariant(), table.Name.ToUpperInvariant());

    public override StorageTable Another(StorageTable table) =>
        new(table.Schema, $"other_{table.Name}");

    protected override string CreateSql(Func<string, StorageTable> table) =>
        string.Join(
            '\n',
            SqliteMessagingSchema.CreateOutboxTableSql(table("outbox")),
            SqliteMessagingSchema.CreateInboxTableSql(table("inbox")),
            SqliteMessagingSchema.CreateDueIntentTableSql(table("due")),
            SqliteMessagingSchema.CreateContributionTablesSql(
                table("sets"),
                table("contributions")
            ),
            SqliteMessagingSchema.CreateRecurringIntentTableSql(table("recurring")),
            SqliteMessagingSchema.CreateWorkflowTableSql(table("workflows"))
        );

    public override IReadOnlyList<StorageRegistration> Calls<TStore>(
        Func<string, StorageTable> table
    ) =>
        [
            new(
                nameof(SqliteOutboxServiceCollectionExtensions.AddSqliteOutbox),
                services => services.AddSqliteOutbox<TStore>(table("outbox")),
                $"outbox table {table("outbox")}"
            ),
            new(
                nameof(SqliteOutboxServiceCollectionExtensions.AddSqliteOutboxDeadLetters),
                services => services.AddSqliteOutboxDeadLetters<TStore>(table("outbox")),
                $"outbox table {table("outbox")}"
            ),
            new(
                nameof(SqliteOutboxServiceCollectionExtensions.AddSqliteOutboxDispatcher),
                services =>
                    services.AddSqliteOutboxDispatcher<TStore, RecordingPublisher>(
                        table("outbox"),
                        Dispatch
                    ),
                $"outbox table {table("outbox")}"
            ),
            new(
                nameof(SqliteInboxServiceCollectionExtensions.AddSqliteInbox),
                services => services.AddSqliteInbox<TStore>(table("inbox")),
                $"inbox table {table("inbox")}"
            ),
            new(
                nameof(SqliteInboxServiceCollectionExtensions.AddSqliteInboxDeadLetters),
                services => services.AddSqliteInboxDeadLetters<TStore>(table("inbox")),
                $"inbox table {table("inbox")}"
            ),
            new(
                nameof(SqliteInboxServiceCollectionExtensions.AddSqliteInboxProcessor),
                services => services.AddSqliteInboxProcessor<TStore>(table("inbox"), TimeSpan.Zero),
                $"inbox table {table("inbox")}"
            ),
            new(
                nameof(SqliteDueIntentServiceCollectionExtensions.AddSqliteDueIntents),
                services => services.AddSqliteDueIntents<TStore>(table("due"), table("outbox")),
                $"due-intent table {table("due")}",
                $"outbox table {table("outbox")}"
            ),
            new(
                nameof(SqliteContributionSetServiceCollectionExtensions.AddSqliteContributionSets),
                services =>
                    services.AddSqliteContributionSets<TStore>(
                        table("sets"),
                        table("contributions")
                    ),
                $"contribution-set table {table("sets")}",
                $"contribution table {table("contributions")}"
            ),
            new(
                nameof(SqliteRecurringIntentsServiceCollectionExtensions.AddSqliteRecurringIntents),
                services => services.AddSqliteRecurringIntents<TStore>(table("recurring")),
                $"recurring-intent table {table("recurring")}"
            ),
            new(
                nameof(SqliteWorkflowServiceCollectionExtensions.AddSqliteWorkflow),
                services =>
                    services.AddSqliteWorkflow<TStore, Start<TStore>, State<TStore>>(
                        table("workflows"),
                        Definition<TStore>()
                    ),
                $"workflow table {table("workflows")}"
            ),
        ];

    public override void AddDispatcher<TStore, TPublisher>(
        IServiceCollection services,
        StorageTable table,
        OutboxDispatchOptions options
    ) => services.AddSqliteOutboxDispatcher<TStore, TPublisher>(table, options);

    public override void AddProcessor<TStore>(
        IServiceCollection services,
        StorageTable table,
        TimeSpan retryDelay
    ) => services.AddSqliteInboxProcessor<TStore>(table, retryDelay);
}
