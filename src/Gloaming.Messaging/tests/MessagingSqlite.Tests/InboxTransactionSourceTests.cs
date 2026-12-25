using Gloaming.Messaging.WorkflowBehaviour;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.Messaging.Sqlite.Tests;

public sealed class InboxTransactionSourceTests(SqliteFixture sqlite)
    : InboxTransactionSourceBehaviour(new SqliteDatabase(sqlite));
