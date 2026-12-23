using Gloaming.Messaging.Postgres;
using Gloaming.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

[assembly: CollectionBehavior(CollectionBehavior.CollectionPerAssembly)]
[assembly: AssemblyFixture(typeof(PostgreSqlFixture))]

namespace Gloaming.Messaging.WorkflowPostgres.Tests;

public sealed partial class PostgresWorkflowBehaviour(PostgreSqlFixture postgres)
    : WorkflowBehaviour.ServerWorkflowBehaviour(new PostgreSqlDatabase(postgres))
{
    protected override string MessagingTablesSql =>
        PostgresMessagingSchema.CreateOutboxTableSql(Outbox)
        + PostgresMessagingSchema.CreateInboxTableSql(Inbox);

    protected override IOutbox<TStore> CreateOutbox<TStore>() => new PostgresOutbox<TStore>(Outbox);

    protected override IServiceCollection AddMessaging<TStore>(IServiceCollection services) =>
        services
            .AddPostgresOutbox<TStore>(Outbox)
            .AddPostgresInbox<TStore>(Inbox)
            .AddPostgresInboxProcessor<TStore>(Inbox, new(TimeSpan.FromMilliseconds(1)));

    // Text equality is exact, so the variant is another primary key.
    [Theory]
    [InlineData("Workspace")]
    [InlineData("workspace ")]
    public Task TypeVariant_OfAStoredKey_FindsNoWorkflowAndStartsAnother(string type) =>
        AssertKeyVariantRunsNoTurn("alpha", type, taken: false);
}
