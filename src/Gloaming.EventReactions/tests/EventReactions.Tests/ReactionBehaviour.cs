using Gloaming.EventReactions.TestSupport;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.EventReactions.Tests;

public sealed class PostgresSaveTransactionTests(PostgreSqlFixture postgres)
    : SaveTransactionTests(new PostgreSqlDatabase(postgres));
