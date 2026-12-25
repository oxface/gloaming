using Gloaming.Messaging.WorkflowBehaviour;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.Messaging.SqlServer.IntegrationTests;

public sealed class OpenCancellationTests(SqlServerFixture sqlServer)
    : ServerOpenCancellationBehaviour(new SqlServerDatabase(sqlServer))
{
    protected override string LocalServer(int port) =>
        $"Server=127.0.0.1,{port};Database=unused;User Id=unused;Password=unused;Pooling=false";
}
