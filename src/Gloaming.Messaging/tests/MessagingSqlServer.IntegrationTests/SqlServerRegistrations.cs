using System.Reflection;
using Gloaming.Messaging.StorageBehaviour;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Messaging.SqlServer.IntegrationTests;

// The registration methods of the SQL Server package.
internal sealed class SqlServerRegistrations : StorageRegistrations
{
    public override Assembly Package => typeof(SqlServerMessagingSchema).Assembly;

    protected override string Schema => "dbo";

    public override IReadOnlyList<StorageTable?> InvalidTables { get; } =
    [null, new(new string('s', 129), "inbox"), new("billing", new string('t', 129))];

    // SQL Server compares names as if spaces followed the shorter one.
    public override IReadOnlyList<(
        StorageTable First,
        StorageTable Second
    )> SpellingsOfOneTable { get; } =
    [
        (new("dbo", "Results"), new("DBO", "RESULTS")),
        (new("dbo", "Results"), new("dbo", "Results ")),
        (new("dbo", "Results"), new("dbo ", "Results")),
        (new("dbo", "Results  "), new("DBO ", "RESULTS")),
    ];

    public override IReadOnlyList<(
        StorageTable First,
        StorageTable Second
    )> DifferentTables { get; } = [(new("dbo", "Results"), new("dbo", " Results"))];

    protected override string CreateSql(Func<string, StorageTable> table) =>
        string.Join(
            '\n',
            SqlServerMessagingSchema.CreateOutboxTableSql(table("outbox")),
            SqlServerMessagingSchema.CreateInboxTableSql(table("inbox")),
            SqlServerMessagingSchema.CreateDueIntentTableSql(table("due")),
            SqlServerMessagingSchema.CreateContributionTablesSql(
                table("sets"),
                table("contributions")
            ),
            SqlServerMessagingSchema.CreateRecurringIntentTableSql(table("recurring")),
            SqlServerMessagingSchema.CreateWorkflowTableSql(table("workflows"))
        );

    public override IReadOnlyList<StorageRegistration> Calls<TStore>(
        Func<string, StorageTable> table
    ) =>
        [
            new(
                nameof(SqlServerOutboxServiceCollectionExtensions.AddSqlServerOutbox),
                services => services.AddSqlServerOutbox<TStore>(table("outbox")),
                $"outbox table {table("outbox")}"
            ),
            new(
                nameof(SqlServerOutboxServiceCollectionExtensions.AddSqlServerOutboxDeadLetters),
                services => services.AddSqlServerOutboxDeadLetters<TStore>(table("outbox")),
                $"outbox table {table("outbox")}"
            ),
            new(
                nameof(SqlServerOutboxServiceCollectionExtensions.AddSqlServerOutboxDispatcher),
                services =>
                    services.AddSqlServerOutboxDispatcher<TStore, RecordingPublisher>(
                        table("outbox"),
                        Dispatch
                    ),
                $"outbox table {table("outbox")}"
            ),
            new(
                nameof(SqlServerOutboxServiceCollectionExtensions.AddSqlServerOutboxBacklog),
                services => services.AddSqlServerOutboxBacklog<TStore>(table("outbox")),
                $"outbox table {table("outbox")}"
            ),
            new(
                nameof(SqlServerOutboxServiceCollectionExtensions.AddSqlServerOutboxRetention),
                services => services.AddSqlServerOutboxRetention<TStore>(table("outbox")),
                $"outbox table {table("outbox")}"
            ),
            new(
                nameof(SqlServerInboxServiceCollectionExtensions.AddSqlServerInbox),
                services => services.AddSqlServerInbox<TStore>(table("inbox")),
                $"inbox table {table("inbox")}"
            ),
            new(
                nameof(SqlServerInboxServiceCollectionExtensions.AddSqlServerInboxDeadLetters),
                services => services.AddSqlServerInboxDeadLetters<TStore>(table("inbox")),
                $"inbox table {table("inbox")}"
            ),
            new(
                nameof(SqlServerInboxServiceCollectionExtensions.AddSqlServerInboxProcessor),
                services =>
                    services.AddSqlServerInboxProcessor<TStore>(table("inbox"), TimeSpan.Zero),
                $"inbox table {table("inbox")}"
            ),
            new(
                nameof(SqlServerInboxServiceCollectionExtensions.AddSqlServerInboxBacklog),
                services => services.AddSqlServerInboxBacklog<TStore>(table("inbox")),
                $"inbox table {table("inbox")}"
            ),
            new(
                nameof(SqlServerInboxServiceCollectionExtensions.AddSqlServerInboxRetention),
                services => services.AddSqlServerInboxRetention<TStore>(table("inbox")),
                $"inbox table {table("inbox")}"
            ),
            new(
                nameof(SqlServerDueIntentServiceCollectionExtensions.AddSqlServerDueIntentBacklog),
                services => services.AddSqlServerDueIntentBacklog<TStore>(table("due")),
                $"due-intent table {table("due")}"
            ),
            new(
                nameof(
                    SqlServerDueIntentServiceCollectionExtensions.AddSqlServerDueIntentRetention
                ),
                services => services.AddSqlServerDueIntentRetention<TStore>(table("due")),
                $"due-intent table {table("due")}"
            ),
            new(
                nameof(SqlServerDueIntentServiceCollectionExtensions.AddSqlServerDueIntents),
                services => services.AddSqlServerDueIntents<TStore>(table("due"), table("outbox")),
                $"due-intent table {table("due")}",
                $"outbox table {table("outbox")}"
            ),
            new(
                nameof(
                    SqlServerContributionSetServiceCollectionExtensions.AddSqlServerContributionSets
                ),
                services =>
                    services.AddSqlServerContributionSets<TStore>(
                        table("sets"),
                        table("contributions")
                    ),
                $"contribution-set table {table("sets")}",
                $"contribution table {table("contributions")}"
            ),
            new(
                nameof(
                    SqlServerRecurringIntentsServiceCollectionExtensions.AddSqlServerRecurringIntents
                ),
                services => services.AddSqlServerRecurringIntents<TStore>(table("recurring")),
                $"recurring-intent table {table("recurring")}"
            ),
            new(
                nameof(SqlServerWorkflowServiceCollectionExtensions.AddSqlServerWorkflow),
                services =>
                    services.AddSqlServerWorkflow<TStore, Start<TStore>, State<TStore>>(
                        table("workflows"),
                        Definition<TStore>()
                    ),
                $"workflow table {table("workflows")}"
            ),
            new(
                nameof(SqlServerWorkflowServiceCollectionExtensions.AddSqlServerWorkflowRetention),
                services => services.AddSqlServerWorkflowRetention<TStore>(table("workflows")),
                $"workflow table {table("workflows")}"
            ),
        ];

    public override void AddDispatcher<TStore, TPublisher>(
        IServiceCollection services,
        StorageTable table,
        OutboxDispatchOptions options
    ) => services.AddSqlServerOutboxDispatcher<TStore, TPublisher>(table, options);

    public override void AddProcessor<TStore>(
        IServiceCollection services,
        StorageTable table,
        TimeSpan retryDelay
    ) => services.AddSqlServerInboxProcessor<TStore>(table, retryDelay);
}
