using Gloaming.EventReactions.Behaviour;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.EventReactions.Postgres.Tests;

public sealed class PostgresSaveTransactionTests(PostgreSqlFixture postgres)
    : SaveTransactionBehaviour(new PostgreSqlDatabase(postgres));
