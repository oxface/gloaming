using System.Data.Common;
using System.Reflection;
using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Tests.Infrastructure;
using Npgsql;

namespace Gloaming.Messaging.Postgres.Tests;

// The suite over registered storage on PostgreSQL.
public sealed class RegisteredStorageTests(PostgreSqlFixture postgres) : RegisteredStorageBehaviour
{
    protected override async Task<RegisteredStorageHarness> HarnessAsync()
    {
        var connection = new NpgsqlConnection(
            await postgres.CreateDatabaseAsync(TestContext.Current.CancellationToken)
        );
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        return new Harness(connection);
    }

    private sealed class Harness(NpgsqlConnection connection) : RegisteredStorageHarness
    {
        public override DbConnection Connection => connection;

        public override Assembly Package => typeof(PostgresMessagingSchema).Assembly;

        public override string CreateSql(string prefix) =>
            string.Join(
                '\n',
                PostgresMessagingSchema.CreateOutboxTableSql(Table(prefix, "outbox")),
                PostgresMessagingSchema.CreateInboxTableSql(Table(prefix, "inbox")),
                PostgresMessagingSchema.CreateDueIntentTableSql(Table(prefix, "due")),
                PostgresMessagingSchema.CreateContributionTablesSql(
                    Table(prefix, "sets"),
                    Table(prefix, "contributions")
                ),
                PostgresMessagingSchema.CreateRecurringIntentTableSql(Table(prefix, "recurring")),
                PostgresMessagingSchema.CreateWorkflowTableSql(Table(prefix, "workflows"))
            );

        public override IReadOnlyList<StorageRegistration> Registrations<TStore>(string prefix) =>
            [
                new(
                    nameof(PostgresOutboxServiceCollectionExtensions.AddPostgresOutbox),
                    services => services.AddPostgresOutbox<TStore>(Table(prefix, "outbox")),
                    $"outbox table public.{prefix}_outbox"
                ),
                new(
                    nameof(PostgresOutboxServiceCollectionExtensions.AddPostgresOutboxDeadLetters),
                    services =>
                        services.AddPostgresOutboxDeadLetters<TStore>(Table(prefix, "outbox")),
                    $"outbox table public.{prefix}_outbox"
                ),
                new(
                    nameof(PostgresOutboxServiceCollectionExtensions.AddPostgresOutboxDispatcher),
                    services =>
                        services.AddPostgresOutboxDispatcher<TStore, RecordingPublisher>(
                            Table(prefix, "outbox"),
                            Dispatch
                        ),
                    $"outbox table public.{prefix}_outbox"
                ),
                new(
                    nameof(PostgresInboxServiceCollectionExtensions.AddPostgresInbox),
                    services => services.AddPostgresInbox<TStore>(Table(prefix, "inbox")),
                    $"inbox table public.{prefix}_inbox"
                ),
                new(
                    nameof(PostgresInboxServiceCollectionExtensions.AddPostgresInboxDeadLetters),
                    services =>
                        services.AddPostgresInboxDeadLetters<TStore>(Table(prefix, "inbox")),
                    $"inbox table public.{prefix}_inbox"
                ),
                new(
                    nameof(PostgresInboxServiceCollectionExtensions.AddPostgresInboxProcessor),
                    services =>
                        services.AddPostgresInboxProcessor<TStore>(
                            Table(prefix, "inbox"),
                            TimeSpan.Zero
                        ),
                    $"inbox table public.{prefix}_inbox"
                ),
                new(
                    nameof(PostgresDueIntentServiceCollectionExtensions.AddPostgresDueIntents),
                    services =>
                        services.AddPostgresDueIntents<TStore>(
                            Table(prefix, "due"),
                            Table(prefix, "outbox")
                        ),
                    $"due-intent table public.{prefix}_due",
                    $"outbox table public.{prefix}_outbox"
                ),
                new(
                    nameof(
                        PostgresDueIntentServiceCollectionExtensions.AddPostgresContributionSets
                    ),
                    services =>
                        services.AddPostgresContributionSets<TStore>(
                            Table(prefix, "sets"),
                            Table(prefix, "contributions")
                        ),
                    $"contribution-set table public.{prefix}_sets",
                    $"contribution table public.{prefix}_contributions"
                ),
                new(
                    nameof(PostgresRecurrenceServiceCollectionExtensions.AddPostgresRecurrence),
                    services => services.AddPostgresRecurrence<TStore>(Table(prefix, "recurring")),
                    $"recurring-intent table public.{prefix}_recurring"
                ),
                new(
                    nameof(PostgresWorkflowServiceCollectionExtensions.AddPostgresWorkflow),
                    services =>
                        services.AddPostgresWorkflow<TStore, Start<TStore>, State<TStore>>(
                            Table(prefix, "workflows"),
                            Definition<TStore>()
                        ),
                    $"workflow table public.{prefix}_workflows"
                ),
            ];

        public override ValueTask DisposeAsync() => connection.DisposeAsync();

        private static StorageTable Table(string prefix, string role) =>
            new("public", $"{prefix}_{role}");
    }
}
