using Gloaming.Messaging.WorkflowBehaviour;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.Messaging.Postgres.Tests;

public sealed class InboxTransactionSourceTests(PostgreSqlFixture postgres)
    : InboxTransactionSourceBehaviour(new PostgreSqlDatabase(postgres));
