using System.Reflection;
using Gloaming.Messaging.StorageBehaviour;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Messaging.Postgres.Tests;

// The registration methods of the PostgreSQL package.
internal sealed class PostgresRegistrations : StorageRegistrations
{
    public override Assembly Package => typeof(PostgresMessagingSchema).Assembly;

    protected override string Schema => "public";

    public override IReadOnlyList<StorageTable?> InvalidTables { get; } =
    [null, new(new string('s', 64), "inbox"), new("billing", new string('t', 64))];

    public override IReadOnlyList<(
        StorageTable First,
        StorageTable Second
    )> SpellingsOfOneTable { get; } = [];

    // PostgreSQL compares every character.
    public override IReadOnlyList<(
        StorageTable First,
        StorageTable Second
    )> DifferentTables { get; } =
    [
        (new("billing", "messages"), new("billing", "MESSAGES")),
        (new("billing", "messages"), new("BILLING", "messages")),
        (new("billing", "messages"), new("billing", "messages ")),
    ];

    protected override string CreateSql(Func<string, StorageTable> table) =>
        string.Join(
            '\n',
            PostgresMessagingSchema.CreateOutboxTableSql(table("outbox")),
            PostgresMessagingSchema.CreateInboxTableSql(table("inbox")),
            PostgresMessagingSchema.CreateDueIntentTableSql(table("due")),
            PostgresMessagingSchema.CreateContributionTablesSql(
                table("sets"),
                table("contributions")
            ),
            PostgresMessagingSchema.CreateRecurringIntentTableSql(table("recurring")),
            PostgresMessagingSchema.CreateWorkflowTableSql(table("workflows"))
        );

    public override IReadOnlyList<StorageRegistration> Calls<TStore>(
        Func<string, StorageTable> table
    ) =>
        [
            new(
                nameof(PostgresOutboxServiceCollectionExtensions.AddPostgresOutbox),
                services => services.AddPostgresOutbox<TStore>(table("outbox")),
                $"outbox table {table("outbox")}"
            ),
            new(
                nameof(PostgresOutboxServiceCollectionExtensions.AddPostgresOutboxDeadLetters),
                services => services.AddPostgresOutboxDeadLetters<TStore>(table("outbox")),
                $"outbox table {table("outbox")}"
            ),
            new(
                nameof(PostgresOutboxServiceCollectionExtensions.AddPostgresOutboxDispatcher),
                services =>
                    services.AddPostgresOutboxDispatcher<TStore, RecordingPublisher>(
                        table("outbox"),
                        Dispatch
                    ),
                $"outbox table {table("outbox")}"
            ),
            new(
                nameof(PostgresOutboxServiceCollectionExtensions.AddPostgresOutboxBacklog),
                services => services.AddPostgresOutboxBacklog<TStore>(table("outbox")),
                $"outbox table {table("outbox")}"
            ),
            new(
                nameof(PostgresOutboxServiceCollectionExtensions.AddPostgresOutboxRetention),
                services => services.AddPostgresOutboxRetention<TStore>(table("outbox")),
                $"outbox table {table("outbox")}"
            ),
            new(
                nameof(PostgresInboxServiceCollectionExtensions.AddPostgresInbox),
                services => services.AddPostgresInbox<TStore>(table("inbox")),
                $"inbox table {table("inbox")}"
            ),
            new(
                nameof(PostgresInboxServiceCollectionExtensions.AddPostgresInboxDeadLetters),
                services => services.AddPostgresInboxDeadLetters<TStore>(table("inbox")),
                $"inbox table {table("inbox")}"
            ),
            new(
                nameof(PostgresInboxServiceCollectionExtensions.AddPostgresInboxProcessor),
                services =>
                    services.AddPostgresInboxProcessor<TStore>(table("inbox"), TimeSpan.Zero),
                $"inbox table {table("inbox")}"
            ),
            new(
                nameof(PostgresInboxServiceCollectionExtensions.AddPostgresInboxBacklog),
                services => services.AddPostgresInboxBacklog<TStore>(table("inbox")),
                $"inbox table {table("inbox")}"
            ),
            new(
                nameof(PostgresInboxServiceCollectionExtensions.AddPostgresInboxRetention),
                services => services.AddPostgresInboxRetention<TStore>(table("inbox")),
                $"inbox table {table("inbox")}"
            ),
            new(
                nameof(PostgresDueIntentServiceCollectionExtensions.AddPostgresDueIntentBacklog),
                services => services.AddPostgresDueIntentBacklog<TStore>(table("due")),
                $"due-intent table {table("due")}"
            ),
            new(
                nameof(PostgresDueIntentServiceCollectionExtensions.AddPostgresDueIntentRetention),
                services => services.AddPostgresDueIntentRetention<TStore>(table("due")),
                $"due-intent table {table("due")}"
            ),
            new(
                nameof(PostgresDueIntentServiceCollectionExtensions.AddPostgresDueIntents),
                services => services.AddPostgresDueIntents<TStore>(table("due"), table("outbox")),
                $"due-intent table {table("due")}",
                $"outbox table {table("outbox")}"
            ),
            new(
                nameof(
                    PostgresContributionSetServiceCollectionExtensions.AddPostgresContributionSets
                ),
                services =>
                    services.AddPostgresContributionSets<TStore>(
                        table("sets"),
                        table("contributions")
                    ),
                $"contribution-set table {table("sets")}",
                $"contribution table {table("contributions")}"
            ),
            new(
                nameof(
                    PostgresRecurringIntentsServiceCollectionExtensions.AddPostgresRecurringIntents
                ),
                services => services.AddPostgresRecurringIntents<TStore>(table("recurring")),
                $"recurring-intent table {table("recurring")}"
            ),
            new(
                nameof(PostgresWorkflowServiceCollectionExtensions.AddPostgresWorkflow),
                services =>
                    services.AddPostgresWorkflow<TStore, Start<TStore>, State<TStore>>(
                        table("workflows"),
                        Definition<TStore>()
                    ),
                $"workflow table {table("workflows")}"
            ),
            new(
                nameof(PostgresWorkflowServiceCollectionExtensions.AddPostgresWorkflowRetention),
                services => services.AddPostgresWorkflowRetention<TStore>(table("workflows")),
                $"workflow table {table("workflows")}"
            ),
        ];

    public override void AddDispatcher<TStore, TPublisher>(
        IServiceCollection services,
        StorageTable table,
        OutboxDispatchOptions options
    ) => services.AddPostgresOutboxDispatcher<TStore, TPublisher>(table, options);

    public override void AddProcessor<TStore>(
        IServiceCollection services,
        StorageTable table,
        TimeSpan retryDelay
    ) => services.AddPostgresInboxProcessor<TStore>(table, retryDelay);
}
