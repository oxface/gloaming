using Gloaming.Messaging.WorkflowBehaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Gloaming.Messaging.Postgres.Tests;

internal sealed class PostgresWorkflowHarness(PostgreSqlFixture postgres)
    : WorkflowHarness(new PostgreSqlDatabase(postgres))
{
    public override string MessagingTablesSql =>
        PostgresMessagingSchema.CreateWorkflowTableSql(Processes)
        + PostgresMessagingSchema.CreateOutboxTableSql(Outbox)
        + PostgresMessagingSchema.CreateInboxTableSql(Inbox);

    public override void SetRetries(DbContextOptionsBuilder options, int maxRetryCount) =>
        options.UseNpgsql(provider => provider.EnableRetryOnFailure(maxRetryCount));

    public override IWorkflow<TStart, TState> CreateWorkflow<TStore, TStart, TState>(
        WorkflowDefinition<TStart, TState> definition
    ) =>
        new PostgresWorkflow<TStore, TStart, TState>(
            Processes,
            new PostgresOutbox<TStore>(Outbox),
            definition
        );

    public override IServiceCollection AddMessaging<TStore>(IServiceCollection services) =>
        services
            .AddPostgresOutbox<TStore>(Outbox)
            .AddPostgresInbox<TStore>(Inbox)
            .AddPostgresInboxProcessor<TStore>(Inbox, TimeSpan.FromMilliseconds(1));

    public override IServiceCollection AddWorkflow<TStore, TStart, TState>(
        IServiceCollection services,
        WorkflowDefinition<TStart, TState> definition
    ) => services.AddPostgresWorkflow<TStore, TStart, TState>(Processes, definition);

    // One batch on a connection of its own.
    internal static async Task SqlAsync(string connection, string sql)
    {
        await using var owner = new NpgsqlConnection(connection);
        await owner.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new NpgsqlCommand(sql, owner);
        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }
}
