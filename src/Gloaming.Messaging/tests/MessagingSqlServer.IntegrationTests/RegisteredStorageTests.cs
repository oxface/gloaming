using System.Data.Common;
using System.Reflection;
using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.Data.SqlClient;

namespace Gloaming.Messaging.SqlServer.IntegrationTests;

// The suite over registered storage on SQL Server.
public sealed class RegisteredStorageTests(SqlServerFixture sqlServer) : RegisteredStorageBehaviour
{
    protected override async Task<RegisteredStorageHarness> HarnessAsync()
    {
        var connection = new SqlConnection(
            await sqlServer.CreateDatabaseAsync(TestContext.Current.CancellationToken)
        );
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        return new Harness(connection);
    }

    private sealed class Harness(SqlConnection connection) : RegisteredStorageHarness
    {
        public override DbConnection Connection => connection;

        public override Assembly Package => typeof(SqlServerMessagingSchema).Assembly;

        public override string BeginSql => "BEGIN TRANSACTION";

        public override string CreateSql(string prefix) =>
            string.Join(
                '\n',
                SqlServerMessagingSchema.CreateOutboxTableSql(Table(prefix, "outbox")),
                SqlServerMessagingSchema.CreateInboxTableSql(Table(prefix, "inbox")),
                SqlServerMessagingSchema.CreateWorkflowTableSql(Table(prefix, "workflows"))
            );

        public override IReadOnlyList<StorageRegistration> Registrations<TStore>(string prefix) =>
            [
                new(
                    nameof(SqlServerOutboxServiceCollectionExtensions.AddSqlServerOutbox),
                    services => services.AddSqlServerOutbox<TStore>(Table(prefix, "outbox")),
                    $"outbox table dbo.{prefix}_outbox"
                ),
                new(
                    nameof(
                        SqlServerOutboxServiceCollectionExtensions.AddSqlServerOutboxDeadLetters
                    ),
                    services =>
                        services.AddSqlServerOutboxDeadLetters<TStore>(Table(prefix, "outbox")),
                    $"outbox table dbo.{prefix}_outbox"
                ),
                new(
                    nameof(SqlServerOutboxServiceCollectionExtensions.AddSqlServerOutboxDispatcher),
                    services =>
                        services.AddSqlServerOutboxDispatcher<TStore, RecordingPublisher>(
                            Table(prefix, "outbox"),
                            Dispatch
                        ),
                    $"outbox table dbo.{prefix}_outbox"
                ),
                new(
                    nameof(SqlServerInboxServiceCollectionExtensions.AddSqlServerInbox),
                    services => services.AddSqlServerInbox<TStore>(Table(prefix, "inbox")),
                    $"inbox table dbo.{prefix}_inbox"
                ),
                new(
                    nameof(SqlServerInboxServiceCollectionExtensions.AddSqlServerInboxDeadLetters),
                    services =>
                        services.AddSqlServerInboxDeadLetters<TStore>(Table(prefix, "inbox")),
                    $"inbox table dbo.{prefix}_inbox"
                ),
                new(
                    nameof(SqlServerInboxServiceCollectionExtensions.AddSqlServerInboxProcessor),
                    services =>
                        services.AddSqlServerInboxProcessor<TStore>(
                            Table(prefix, "inbox"),
                            TimeSpan.Zero
                        ),
                    $"inbox table dbo.{prefix}_inbox"
                ),
                new(
                    nameof(SqlServerWorkflowServiceCollectionExtensions.AddSqlServerWorkflow),
                    services =>
                        services.AddSqlServerWorkflow<TStore, Start<TStore>, State<TStore>>(
                            Table(prefix, "workflows"),
                            Definition<TStore>()
                        ),
                    $"workflow table dbo.{prefix}_workflows"
                ),
            ];

        public override ValueTask DisposeAsync() => connection.DisposeAsync();

        private static StorageTable Table(string prefix, string role) =>
            new("dbo", $"{prefix}_{role}");
    }
}
