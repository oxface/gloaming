using System.Data.Common;
using System.Reflection;
using Gloaming.Messaging.StorageBehaviour;
using Microsoft.Data.Sqlite;

namespace Gloaming.Messaging.Sqlite.Tests;

// The suite over registered storage on SQLite.
public sealed class RegisteredStorageTests : RegisteredStorageBehaviour
{
    protected override async Task<RegisteredStorageHarness> HarnessAsync()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        return new Harness(connection);
    }

    private sealed class Harness(SqliteConnection connection) : RegisteredStorageHarness
    {
        public override DbConnection Connection => connection;

        public override Assembly Package => typeof(SqliteMessagingSchema).Assembly;

        public override string CreateSql(string prefix) =>
            string.Join(
                '\n',
                SqliteMessagingSchema.CreateOutboxTableSql(Table(prefix, "outbox")),
                SqliteMessagingSchema.CreateInboxTableSql(Table(prefix, "inbox")),
                SqliteMessagingSchema.CreateDueIntentTableSql(Table(prefix, "due")),
                SqliteMessagingSchema.CreateContributionTablesSql(
                    Table(prefix, "sets"),
                    Table(prefix, "contributions")
                ),
                SqliteMessagingSchema.CreateRecurringIntentTableSql(Table(prefix, "recurring")),
                SqliteMessagingSchema.CreateWorkflowTableSql(Table(prefix, "workflows"))
            );

        public override IReadOnlyList<StorageRegistration> Registrations<TStore>(string prefix) =>
            [
                new(
                    nameof(SqliteOutboxServiceCollectionExtensions.AddSqliteOutbox),
                    services => services.AddSqliteOutbox<TStore>(Table(prefix, "outbox")),
                    $"outbox table main.{prefix}_outbox"
                ),
                new(
                    nameof(SqliteOutboxServiceCollectionExtensions.AddSqliteOutboxDeadLetters),
                    services =>
                        services.AddSqliteOutboxDeadLetters<TStore>(Table(prefix, "outbox")),
                    $"outbox table main.{prefix}_outbox"
                ),
                new(
                    nameof(SqliteOutboxServiceCollectionExtensions.AddSqliteOutboxDispatcher),
                    services =>
                        services.AddSqliteOutboxDispatcher<TStore, RecordingPublisher>(
                            Table(prefix, "outbox"),
                            Dispatch
                        ),
                    $"outbox table main.{prefix}_outbox"
                ),
                new(
                    nameof(SqliteInboxServiceCollectionExtensions.AddSqliteInbox),
                    services => services.AddSqliteInbox<TStore>(Table(prefix, "inbox")),
                    $"inbox table main.{prefix}_inbox"
                ),
                new(
                    nameof(SqliteInboxServiceCollectionExtensions.AddSqliteInboxDeadLetters),
                    services => services.AddSqliteInboxDeadLetters<TStore>(Table(prefix, "inbox")),
                    $"inbox table main.{prefix}_inbox"
                ),
                new(
                    nameof(SqliteInboxServiceCollectionExtensions.AddSqliteInboxProcessor),
                    services =>
                        services.AddSqliteInboxProcessor<TStore>(
                            Table(prefix, "inbox"),
                            TimeSpan.Zero
                        ),
                    $"inbox table main.{prefix}_inbox"
                ),
                new(
                    nameof(SqliteDueIntentServiceCollectionExtensions.AddSqliteDueIntents),
                    services =>
                        services.AddSqliteDueIntents<TStore>(
                            Table(prefix, "due"),
                            Table(prefix, "outbox")
                        ),
                    $"due-intent table main.{prefix}_due",
                    $"outbox table main.{prefix}_outbox"
                ),
                new(
                    nameof(SqliteDueIntentServiceCollectionExtensions.AddSqliteContributionSets),
                    services =>
                        services.AddSqliteContributionSets<TStore>(
                            Table(prefix, "sets"),
                            Table(prefix, "contributions")
                        ),
                    $"contribution-set table main.{prefix}_sets",
                    $"contribution table main.{prefix}_contributions"
                ),
                new(
                    nameof(SqliteRecurrenceServiceCollectionExtensions.AddSqliteRecurrence),
                    services => services.AddSqliteRecurrence<TStore>(Table(prefix, "recurring")),
                    $"recurring-intent table main.{prefix}_recurring"
                ),
                new(
                    nameof(SqliteWorkflowServiceCollectionExtensions.AddSqliteWorkflow),
                    services =>
                        services.AddSqliteWorkflow<TStore, Start<TStore>, State<TStore>>(
                            Table(prefix, "workflows"),
                            Definition<TStore>()
                        ),
                    $"workflow table main.{prefix}_workflows"
                ),
            ];

        public override ValueTask DisposeAsync() => connection.DisposeAsync();

        private static StorageTable Table(string prefix, string role) =>
            new("main", $"{prefix}_{role}");
    }
}
