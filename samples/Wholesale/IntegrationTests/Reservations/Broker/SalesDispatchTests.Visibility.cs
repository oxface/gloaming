using System.Text.Json;
using Gloaming.Samples.Wholesale.Worker.Broker;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.Samples.Wholesale.IntegrationTests.Reservations.Broker;

// Composes: Messaging outbox inspection under the restricted Sales dispatch login.
public sealed partial class SalesDispatchTests
{
    [Fact(Timeout = 60_000)]
    public async Task RestrictedInspectionProcessReadsBothTenantsWithoutBrokerAndLeavesClaimsUnchanged()
    {
        var token = TestContext.Current.CancellationToken;
        await using var proof = await SalesDispatchProof.CreateAsync(postgres, rabbit, token);
        await proof.Workflow.StartAsync(Request(), token);
        await proof.Workflow.StartAsync(Request(), token, WorkflowProof.Beta);
        var environment = proof.Environment;
        environment.Remove("ConnectionStrings__RabbitMq");
        await using var inspection = new ChildHost(
            typeof(WorkflowComposition).Assembly,
            environment,
            "--role",
            "inspect-sales-outbox"
        );
        Assert.True(await inspection.WaitForExitAsync(token) == 0, inspection.Output);
        var expected = new Dictionary<string, long>(StringComparer.Ordinal)
        {
            ["inventory.issue-stock"] = 2,
            ["inventory.reserve-stock"] = 0,
            ["inventory.release-reservation"] = 0,
        };

        var lines = inspection.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        foreach (string line in lines)
        {
            using var document = JsonDocument.Parse(line);
            var result = document.RootElement;
            var route = Assert.IsType<string>(result.GetProperty("RouteKey").GetString());
            Assert.True(
                expected.Remove(route, out long count),
                $"Unexpected or repeated route: {route}"
            );
            var backlog = result.GetProperty("Backlog");
            Assert.Equal(count, backlog.GetProperty("Pending").GetInt64());
            Assert.Equal(count, backlog.GetProperty("Eligible").GetInt64());
            Assert.Equal(0, backlog.GetProperty("Leased").GetInt64());
        }

        Assert.Empty(expected);
        Assert.Equal(
            2,
            await proof.CountAsync(
                "SELECT count(*) FROM sales.outbox_messages WHERE attempts = 0 AND revision = 0 AND lease_token IS NULL",
                token
            )
        );
        Assert.DoesNotContain("Payload", inspection.Output, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("TenantKey", inspection.Output, StringComparison.OrdinalIgnoreCase);
    }
}
