using System.Text.Json;
using Gloaming.Samples.Wholesale.Sales.Contracts;
using Gloaming.Samples.Wholesale.Worker;
using Gloaming.Samples.Wholesale.Worker.Broker;
using Gloaming.Tests.Infrastructure;
using Npgsql;

namespace Gloaming.Samples.Wholesale.IntegrationTests.Reservations.Local;

// Composes: the Messaging outbox with PostgreSQL privileges on the worker's restricted logins.
// Protects: the worker's login check, and what the broker host does without a broker.
public sealed class WorkerRoleTests(PostgreSqlFixture postgres)
{
    private static StartStockReservationOrder Request() =>
        LocalWorkflowProof.Request(Guid.NewGuid(), Guid.NewGuid());

    // The clauses of the shared login check that no API login test covers. The next test
    // shows that the worker's roles run the check before business work.
    [Theory(Timeout = 60_000)]
    [InlineData("GRANT SELECT (display_name) ON sales.customer_profiles TO PUBLIC")]
    [InlineData("GRANT pg_read_all_data TO {role}")]
    [InlineData("ALTER ROLE {role} BYPASSRLS")]
    [InlineData(
        "ALTER TABLE sales.customer_profiles OWNER TO {role}; REVOKE ALL ON sales.customer_profiles FROM {role}"
    )]
    [InlineData("ALTER SCHEMA sales OWNER TO {role}; REVOKE CREATE ON SCHEMA sales FROM {role}")]
    [InlineData(
        "ALTER DATABASE {database} OWNER TO {role}; REVOKE CREATE ON DATABASE {database} FROM {role}"
    )]
    [InlineData("GRANT UPDATE (attempts) ON sales.outbox_messages TO {role} WITH GRANT OPTION")]
    public async Task SalesWorkerLogin_WithAnInheritedRightOwnershipBypassRlsOrGrantOption_IsRefused(
        string fault
    )
    {
        var token = TestContext.Current.CancellationToken;
        await using var proof = await LocalWorkflowProof.CreateAsync(postgres, token);
        await WorkerLogins.VerifySalesAsync(proof.SalesLogin, token);
        using var identifiers = new NpgsqlCommandBuilder();
        var login = new NpgsqlConnectionStringBuilder(proof.SalesLogin);
        await Sql.ExecuteAsync(
            proof.Sales,
            fault
                .Replace(
                    "{role}",
                    identifiers.QuoteIdentifier(login.Username!),
                    StringComparison.Ordinal
                )
                .Replace(
                    "{database}",
                    identifiers.QuoteIdentifier(login.Database!),
                    StringComparison.Ordinal
                ),
            token
        );

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            WorkerLogins.VerifySalesAsync(proof.SalesLogin, token)
        );
    }

    // Each fault gives the login one right that nothing else in the check refuses.
    [Theory(Timeout = 60_000)]
    [InlineData("GRANT DELETE ON sales.customer_profiles TO {role}")]
    [InlineData("CREATE SCHEMA undeclared; GRANT USAGE ON SCHEMA undeclared TO {role}")]
    [InlineData("GRANT CREATE ON SCHEMA sales TO {role}")]
    [InlineData("GRANT USAGE ON SCHEMA sales TO {role} WITH GRANT OPTION")]
    public async Task SalesWorkerLogin_WithARightBeyondItsDeclaration_IsRefused(string fault)
    {
        var token = TestContext.Current.CancellationToken;
        await using var proof = await LocalWorkflowProof.CreateAsync(postgres, token);
        using var identifiers = new NpgsqlCommandBuilder();
        string role = new NpgsqlConnectionStringBuilder(proof.SalesLogin).Username!;
        await Sql.ExecuteAsync(
            proof.Sales,
            fault.Replace("{role}", identifiers.QuoteIdentifier(role), StringComparison.Ordinal),
            token
        );

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            WorkerLogins.VerifySalesAsync(proof.SalesLogin, token)
        );
        Assert.Contains(role, failure.Message, StringComparison.Ordinal);
    }

    // The local host's own case is in ProcessRecoveryTests.
    [Fact(Timeout = 60_000)]
    public async Task BrokerRunRole_OnTheSetupLogin_ExitsBeforeReachingTheBroker()
    {
        var token = TestContext.Current.CancellationToken;
        using var broker = new ConnectionListener();
        await using var proof = await LocalWorkflowProof.CreateAsync(postgres, token);
        // The migrated databases' owner, which is the container's superuser.
        var environment = proof.Environment;
        environment["Transport"] = "broker";
        environment["ConnectionStrings__RabbitMq"] = broker.Amqp;
        environment["QueuePrefix"] = "unused";
        environment["ConnectionStrings__Sales"] = proof.Sales;
        environment["ConnectionStrings__Inventory"] = proof.Inventory;
        string stock = Guid.NewGuid().ToString("D");
        await using var child = new ChildHost(
            typeof(WorkflowComposition).Assembly,
            environment,
            "--role",
            "run",
            "--StockId",
            stock,
            "--OrderId",
            Guid.NewGuid().ToString("D"),
            "--FirstStockId",
            stock,
            "--SecondStockId",
            Guid.NewGuid().ToString("D")
        );
        Assert.NotEqual(0, await child.WaitForExitAsync(token));
        Assert.False(broker.Reached);
        Assert.Equal(
            0,
            await Sql.CountAsync(
                proof.Inventory,
                "SELECT count(*) FROM inventory.event_streams",
                token
            )
        );
        Assert.Equal(
            0,
            await Sql.CountAsync(
                proof.Sales,
                "SELECT count(*) FROM sales.workflow_instances",
                token
            )
        );
    }

    // One table at a time differs. The login check passes, because the table is there with its grants.
    [Theory(Timeout = 60_000)]
    [InlineData(
        "sales.outbox_messages",
        "DROP INDEX sales.outbox_messages_available_at_queued_at_message_id_idx"
    )]
    [InlineData(
        "sales.command_receipts",
        "ALTER TABLE sales.command_receipts DROP CONSTRAINT command_receipts_format_version_check"
    )]
    [InlineData(
        "inventory.outbox_messages",
        "DROP INDEX inventory.outbox_messages_available_at_queued_at_message_id_idx"
    )]
    public async Task RunRole_WithAGloamingTableThatDiffers_ExitsNamingTheTable(
        string table,
        string change
    )
    {
        var token = TestContext.Current.CancellationToken;
        await using var proof = await LocalWorkflowProof.CreateAsync(postgres, token);
        await Sql.ExecuteAsync(
            table.StartsWith("sales.", StringComparison.Ordinal) ? proof.Sales : proof.Inventory,
            change,
            token
        );
        await using var child = new ChildHost(
            typeof(WorkflowComposition).Assembly,
            proof.Environment,
            "--role",
            "run"
        );

        Assert.NotEqual(0, await child.WaitForExitAsync(token));
        Assert.Contains(table, child.Output, StringComparison.Ordinal);
    }

    [Fact(Timeout = 60_000)]
    public async Task OutboxInspection_WithoutABroker_CountsBothOrganizationsAndClaimsNothing()
    {
        var token = TestContext.Current.CancellationToken;
        await using var proof = await LocalWorkflowProof.CreateAsync(postgres, token);
        await proof.StartAsync(Request(), token);
        await proof.StartAsync(Request(), token, LocalWorkflowProof.Beta);
        var environment = proof.Environment;
        environment["Transport"] = "broker";
        await using var inspection = new ChildHost(
            typeof(WorkflowComposition).Assembly,
            environment,
            "--role",
            "inspect-sales-outbox"
        );
        Assert.True(await inspection.WaitForExitAsync(token) == 0, inspection.Output);
        var expected = new Dictionary<string, long>(StringComparer.Ordinal)
        {
            ["inventory.reserve-stock"] = 2,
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
            await Sql.CountAsync(
                proof.Sales,
                "SELECT count(*) FROM sales.outbox_messages WHERE attempts = 0 AND revision = 0 AND lease_token IS NULL",
                token
            )
        );
        Assert.DoesNotContain("Payload", inspection.Output, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("TenantKey", inspection.Output, StringComparison.OrdinalIgnoreCase);
    }
}
