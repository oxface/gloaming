using Gloaming.Samples.Wholesale.Worker;
using Gloaming.Samples.Wholesale.Worker.Broker;
using Gloaming.Samples.Wholesale.Worker.Local;
using Gloaming.Samples.Wholesale.Worker.Maintenance;
using Gloaming.Tests.Infrastructure;
using Microsoft.Extensions.Configuration;
using Npgsql;

namespace Gloaming.Samples.Wholesale.Tests;

// Protects: only the Worker's setup role creates tables, its Inventory login holds no right beyond
// its declaration and none on the stock catalog, and both hosts check that login. WorkerRoleTests
// has the Sales login and the started executable.
public sealed class WorkerStartupTests(PostgreSqlFixture postgres)
{
    // The owner's login could create tables in these databases, so only the role itself refrains.
    // Each refusal names that login: no role stopped earlier, at a missing setting.
    [Fact(Timeout = 60_000)]
    public async Task EveryRoleButSetup_OnEmptyDatabases_IsRefusedWithoutCreatingATable()
    {
        var token = TestContext.Current.CancellationToken;
        string sales = await postgres.CreateDatabaseAsync(token);
        string inventory = await postgres.CreateDatabaseAsync(token);
        string owner = new NpgsqlConnectionStringBuilder(sales).Username!;
        var wrong = new List<string>();
        long tables = 0;
        foreach (
            var (transport, role) in new[]
            {
                (WorkerModes.Local, WorkerModes.Run),
                (WorkerModes.Local, WorkerModes.Seed),
                (WorkerModes.Local, WorkerModes.Start),
                (WorkerModes.Local, WorkerModes.Read),
                (WorkerModes.Local, WorkerModes.RetryCompensation),
                (WorkerModes.Broker, WorkerModes.Run),
                (WorkerModes.Broker, WorkerModes.Seed),
                (WorkerModes.Broker, WorkerModes.ReserveOrder),
                (WorkerModes.Broker, WorkerModes.ReadOrder),
                (WorkerModes.Broker, WorkerModes.RetryCompensation),
                (WorkerModes.Broker, WorkerModes.InspectSalesOutbox),
                ("", WorkerModes.Inventory),
            }
        )
        {
            var settings = Settings(role, inventory);
            if (role != WorkerModes.Inventory)
                settings["ConnectionStrings:Sales"] = sales;
            if (transport == WorkerModes.Broker && role == WorkerModes.Run)
                settings["ConnectionStrings:RabbitMq"] = "amqp://unused";

            var refusal = await Record.ExceptionAsync(() => RunAsync(transport, settings, token));
            long before = tables;
            tables = await TablesAsync(sales, token) + await TablesAsync(inventory, token);
            if (!IsRefusalOf(refusal, owner) || tables != before)
                wrong.Add(
                    $"{transport} {role}: {tables - before} tables, {refusal?.Message ?? "accepted"}"
                );
        }

        Assert.True(wrong.Count == 0, string.Join(Environment.NewLine, wrong));
    }

    // Only the check of the declared rights refuses these. One database takes them in turn; after
    // each one is revoked the check passes again, so the next right is the only one too many.
    [Fact(Timeout = 60_000)]
    public async Task InventoryWorkerLogin_WithARightBeyondItsDeclaration_IsRefused()
    {
        var token = TestContext.Current.CancellationToken;
        await using var proof = await LocalWorkflowProof.CreateAsync(postgres, token);
        string login = new NpgsqlConnectionStringBuilder(proof.InventoryLogin).Username!;
        using var identifiers = new NpgsqlCommandBuilder();
        string role = identifiers.QuoteIdentifier(login);
        var undetected = new List<string>();
        foreach (
            string right in new[]
            {
                "UPDATE ON inventory.events",
                "DELETE ON inventory.events",
                "DELETE ON inventory.stock_reservations",
                "SELECT ON inventory.\"__EFMigrationsHistory\"",
                "CREATE ON SCHEMA inventory",
            }
        )
        {
            await Sql.ExecuteAsync(proof.Inventory, $"GRANT {right} TO {role}", token);
            var failure = await Record.ExceptionAsync(() =>
                WorkerLogins.VerifyInventoryAsync(proof.InventoryLogin, token)
            );
            if (!IsRefusalOf(failure, login))
                undetected.Add($"{right}: {failure?.GetType().Name ?? "accepted"}");

            await Sql.ExecuteAsync(proof.Inventory, $"REVOKE {right} FROM {role}", token);
            await WorkerLogins.VerifyInventoryAsync(proof.InventoryLogin, token);
        }

        Assert.True(undetected.Count == 0, string.Join(Environment.NewLine, undetected));
    }

    // The catalog shares the schema with the worker's tables, and no worker host uses it.
    [Fact(Timeout = 60_000)]
    public async Task InventoryWorkerLogin_ReadingOrWritingTheStockCatalog_IsDeniedByTheDatabase()
    {
        var token = TestContext.Current.CancellationToken;
        await using var proof = await LocalWorkflowProof.CreateAsync(postgres, token);
        var allowed = new List<string>();
        foreach (
            string statement in new[]
            {
                "SELECT count(*) FROM inventory.stock_availability",
                "INSERT INTO inventory.stock_availability DEFAULT VALUES",
                "UPDATE inventory.stock_availability SET available_quantity = 0",
            }
        )
        {
            var failure = await Record.ExceptionAsync(() =>
                Sql.ExecuteAsync(proof.InventoryLogin, statement, token)
            );
            if (
                failure
                is not PostgresException { SqlState: PostgresErrorCodes.InsufficientPrivilege }
            )
                allowed.Add(
                    $"{statement}: {(failure as PostgresException)?.SqlState ?? failure?.GetType().Name ?? "accepted"}"
                );
        }

        Assert.True(allowed.Count == 0, string.Join(Environment.NewLine, allowed));
    }

    // The Sales login is the right one, so only the check of the Inventory login can refuse. A host
    // without it would seed the stock.
    [Fact(Timeout = 60_000)]
    public async Task WorkflowRole_OnTheInventorySetupLogin_IsRefusedByBothHosts()
    {
        var token = TestContext.Current.CancellationToken;
        await using var proof = await LocalWorkflowProof.CreateAsync(postgres, token);
        string owner = new NpgsqlConnectionStringBuilder(proof.Inventory).Username!;
        var undetected = new List<string>();
        foreach (string transport in new[] { WorkerModes.Local, WorkerModes.Broker })
        {
            var settings = Settings(WorkerModes.Seed, proof.Inventory);
            settings["ConnectionStrings:Sales"] = proof.SalesLogin;
            var refusal = await Record.ExceptionAsync(() => RunAsync(transport, settings, token));
            if (!IsRefusalOf(refusal, owner))
                undetected.Add($"{transport}: {refusal?.Message ?? "accepted"}");
        }

        Assert.True(undetected.Count == 0, string.Join(Environment.NewLine, undetected));
    }

    private static bool IsRefusalOf(Exception? failure, string login) =>
        failure is InvalidOperationException
        && failure.Message.Contains(login, StringComparison.Ordinal);

    // Everything that any of the roles asks for before it opens a connection.
    private static Dictionary<string, string?> Settings(string role, string inventory)
    {
        string id = Guid.NewGuid().ToString("D");
        return new()
        {
            ["Role"] = role,
            ["AdmittedOrganizations:0"] = DemoOrganizations.Alpha,
            ["Organization"] = DemoOrganizations.Alpha,
            ["ConnectionStrings:Inventory"] = inventory,
            ["StockId"] = id,
            ["OrderId"] = id,
            ["OperationId"] = id,
            ["FirstStockId"] = id,
            ["SecondStockId"] = id,
            ["Operation"] = "read",
            ["Id"] = id,
        };
    }

    // The hosts that Program selects.
    private static Task RunAsync(
        string transport,
        Dictionary<string, string?> settings,
        CancellationToken token
    )
    {
        string[] arguments =
        [
            .. settings.SelectMany(entry => new[] { "--" + entry.Key, entry.Value! }),
        ];
        return transport switch
        {
            WorkerModes.Local => LocalHost.RunAsync(arguments),
            WorkerModes.Broker => BrokerHost.RunAsync(arguments),
            _ => BusinessOperations.RunAsync(
                new ConfigurationBuilder().AddCommandLine(arguments).Build(),
                token
            ),
        };
    }

    private static Task<long> TablesAsync(string connection, CancellationToken token) =>
        Sql.CountAsync(
            connection,
            "SELECT count(*) FROM pg_tables WHERE schemaname NOT IN ('pg_catalog', 'information_schema')",
            token
        );
}
