using Gloaming.Messaging.WorkflowBehaviour;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.Messaging.Postgres.Tests;

public sealed class OpenCancellationTests(PostgreSqlFixture postgres)
    : ServerOpenCancellationBehaviour(new PostgreSqlDatabase(postgres))
{
    // Npgsql doesn't end this wait when the token is cancelled, only at the timeout.
    protected override string LocalServer(int port) =>
        $"Host=127.0.0.1;Port={port};Database=unused;Username=unused;Password=unused;Pooling=false;Timeout=1";
}
