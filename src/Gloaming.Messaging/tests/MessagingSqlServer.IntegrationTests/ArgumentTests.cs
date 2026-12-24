using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Messaging.TestSupport;
using Microsoft.Data.SqlClient;

namespace Gloaming.Messaging.SqlServer.IntegrationTests;

public sealed class ArgumentTests()
    : ArgumentBehaviour<ArgumentTests.Billing>(
        new SqlClientHarness<Billing>("Server=unopened", new SqlConnection()),
        new UntouchableTransaction()
    )
{
    public sealed class Billing;
}
