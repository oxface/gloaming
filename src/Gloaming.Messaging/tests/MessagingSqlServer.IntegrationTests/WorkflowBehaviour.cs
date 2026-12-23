using Gloaming.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Messaging.SqlServer.IntegrationTests;

public sealed class SqlServerWorkflowBehaviour(SqlServerFixture sqlServer)
    : WorkflowBehaviour.ServerWorkflowBehaviour(new SqlServerDatabase(sqlServer))
{
    protected override string MessagingTablesSql =>
        SqlServerMessagingSchema.CreateOutboxTableSql(Outbox)
        + SqlServerMessagingSchema.CreateInboxTableSql(Inbox);

    protected override IOutbox<TStore> CreateOutbox<TStore>() =>
        new SqlServerOutbox<TStore>(Outbox);

    protected override IServiceCollection AddMessaging<TStore>(IServiceCollection services) =>
        services
            .AddSqlServerOutbox<TStore>(Outbox)
            .AddSqlServerInbox<TStore>(Inbox)
            .AddSqlServerInboxProcessor<TStore>(Inbox, new(TimeSpan.FromMilliseconds(1)));

    // The default collation ignores case, and equality ignores trailing spaces under every
    // collation, so the variant shares the stored process's primary key.
    [Theory]
    [InlineData("Workspace")]
    [InlineData("workspace ")]
    public Task TypeVariant_OfAStoredKey_FindsNoWorkflowAndCannotStartAnother(string type) =>
        AssertKeyVariantRunsNoTurn("alpha", type, taken: true);
}
