using Gloaming.Messaging.WorkflowBehaviour;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.Messaging.SqlServer.IntegrationTests;

public sealed class InboxTransactionSourceTests(SqlServerFixture sqlServer)
    : InboxTransactionSourceBehaviour(new SqlServerDatabase(sqlServer));
