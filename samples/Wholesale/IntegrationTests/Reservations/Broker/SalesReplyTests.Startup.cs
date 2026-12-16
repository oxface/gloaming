using Gloaming.Samples.Wholesale.Worker.Broker;
using Gloaming.Tests.Infrastructure;
using Npgsql;

namespace Gloaming.Samples.Wholesale.IntegrationTests.Reservations.Broker;

// Composes: Persistence RLS verification and Messaging grants.
// Protects: the reply host's credentials and Organization admission.
public sealed partial class SalesReplyTests
{
    // The runtime database is a listener, so each refusal shows that startup stopped before a
    // connection; the "none" row is the paired control that reaches it.
    [Theory(Timeout = 60_000)]
    [InlineData("none")]
    [InlineData("ConnectionStrings__SalesRepliesSetup")]
    [InlineData("ConnectionStrings__SalesDispatchSetup")]
    [InlineData("ConnectionStrings__SalesDispatch")]
    [InlineData("ConnectionStrings__Sales")]
    [InlineData("ConnectionStrings__Inventory")]
    [InlineData("ConnectionStrings__Access")]
    [InlineData("ConnectionStrings__Setup")]
    [InlineData("ConnectionStrings__RabbitMq")]
    [InlineData("Parameters__postgres-password")]
    public async Task ReplyHostRejectsAlternateCredentialsBeforeConnections(string key)
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        using var database = new ConnectionListener();
        var environment = DemoOrganizations.Admit(
            new()
            {
                ["ConnectionStrings__SalesReplies"] = database.Postgres,
                ["Organization"] = "wholesale-alpha",
                ["Parameters__postgres-password"] = "",
            }
        );
        if (key != "none")
            environment[key] = "deliberately-forbidden-value";

        await using var worker = new ChildHost(
            typeof(WorkflowComposition).Assembly,
            environment,
            "--role",
            "process-sales-replies"
        );
        if (key == "none")
        {
            await database.WaitForConnectionAsync(token);
            return;
        }

        Assert.NotEqual(0, await worker.WaitForExitAsync(token));
        Assert.False(database.Reached);
        Assert.DoesNotContain(
            "deliberately-forbidden-value",
            worker.Output,
            StringComparison.Ordinal
        );
    }

    [Theory(Timeout = 60_000)]
    [InlineData("unknown", true)]
    [InlineData(DemoOrganizations.Beta, true)]
    [InlineData("WHOLESALE-ALPHA", true)]
    [InlineData(" wholesale-alpha", true)]
    // Without a configured set nothing is admitted, not even a demo Organization.
    [InlineData(DemoOrganizations.Alpha, false)]
    // The paired control: an admitted Organization goes on to open the runtime connection.
    [InlineData(DemoOrganizations.Alpha, true)]
    public async Task OrganizationAdmissionPrecedesDatabaseConnections(
        string organization,
        bool configured
    )
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        using var database = new ConnectionListener();
        var environment = new Dictionary<string, string>
        {
            ["ConnectionStrings__SalesReplies"] = database.Postgres,
            ["Organization"] = organization,
            ["Parameters__postgres-password"] = "",
        };
        if (configured)
            environment["AdmittedOrganizations__0"] = DemoOrganizations.Alpha;

        await using var worker = new ChildHost(
            typeof(WorkflowComposition).Assembly,
            environment,
            "--role",
            "process-sales-replies"
        );
        if (configured && organization == DemoOrganizations.Alpha)
        {
            await database.WaitForConnectionAsync(token);
            return;
        }

        Assert.NotEqual(0, await worker.WaitForExitAsync(token));
        Assert.False(database.Reached);
    }

    // Each fault leaves a retained reply that a started host would process; the "none" row is
    // the paired control on the same storage, which processes it.
    [Theory(Timeout = 60_000)]
    [InlineData("none")]
    [InlineData("admin-login")]
    [InlineData("bypassrls")]
    [InlineData("membership")]
    [InlineData("revoked-owner")]
    [InlineData("inbox-envelope-update")]
    [InlineData("outbox-payload-read")]
    [InlineData("outbox-delivery-update")]
    [InlineData("other-table-column")]
    [InlineData("disabled-rls")]
    [InlineData("no-force")]
    [InlineData("extra-policy")]
    [InlineData("restrictive-policy")]
    [InlineData("implicit-with-check")]
    [InlineData("missing-update")]
    [InlineData("tenant-baseline")]
    [InlineData("outbox-policy")]
    [InlineData("missing-outbox-key-read")]
    [InlineData("global-outbox-read")]
    public async Task RuntimeRejectsUnsafeRolesPoliciesAndEffectiveColumnGrants(string fault)
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        await using var proof = await SalesReplyProof.CreateAsync(postgres, rabbit, token);
        var order = await proof.Reservations.StartAsync(SalesReplyProof.Request(), token);
        await proof.IntakeAsync(await proof.ReplyAsync(order.OrderId, token), token);
        using var identifiers = new NpgsqlCommandBuilder();
        string role = identifiers.QuoteIdentifier(
            new NpgsqlConnectionStringBuilder(proof.Runtime).Username!
        );
        if (fault is not ("none" or "admin-login"))
            await proof.SqlAsync(
                fault switch
                {
                    "bypassrls" => $"ALTER ROLE {role} BYPASSRLS",
                    "membership" => $"GRANT pg_read_all_data TO {role}",
                    "revoked-owner" =>
                        $"ALTER TABLE sales.customer_profiles OWNER TO {role}; REVOKE ALL ON sales.customer_profiles FROM {role}",
                    "inbox-envelope-update" =>
                        $"GRANT UPDATE (tenant_key) ON sales.inbox_messages TO {role}",
                    "outbox-payload-read" =>
                        $"GRANT SELECT (payload) ON sales.outbox_messages TO {role}",
                    "outbox-delivery-update" =>
                        $"GRANT UPDATE (attempts) ON sales.outbox_messages TO {role}",
                    "other-table-column" =>
                        "GRANT SELECT (display_name) ON sales.customer_profiles TO PUBLIC",
                    "disabled-rls" =>
                        "ALTER TABLE sales.workflow_instances DISABLE ROW LEVEL SECURITY",
                    "no-force" => "ALTER TABLE sales.inbox_messages NO FORCE ROW LEVEL SECURITY",
                    "extra-policy" =>
                        "CREATE POLICY unsafe_extra ON sales.inbox_messages USING (true)",
                    "restrictive-policy" =>
                        "CREATE POLICY unreviewed ON sales.workflow_instances AS RESTRICTIVE USING (true)",
                    "implicit-with-check" =>
                        "DROP POLICY gloaming_tenant ON sales.workflow_instances; CREATE POLICY gloaming_tenant ON sales.workflow_instances USING (true)",
                    "missing-update" =>
                        $"REVOKE UPDATE (available_at) ON sales.inbox_messages FROM {role}",
                    "tenant-baseline" =>
                        $"ALTER ROLE {role} SET app.tenant_key = 'wholesale-alpha'",
                    "outbox-policy" =>
                        "DROP POLICY wholesale_outbox_enqueue ON sales.outbox_messages",
                    "missing-outbox-key-read" =>
                        $"REVOKE SELECT (message_id) ON sales.outbox_messages FROM {role}",
                    "global-outbox-read" =>
                        "ALTER POLICY wholesale_outbox_read ON sales.outbox_messages USING (true)",
                    _ => throw new InvalidOperationException("Unknown startup fault."),
                },
                token
            );

        var environment = proof.Environment();
        if (fault == "admin-login")
            environment["ConnectionStrings__SalesReplies"] = proof.Workflow.SalesConnection;

        await using var worker = proof.StartWorker(environment: environment);
        const string processed =
            "SELECT count(*) FROM sales.inbox_messages WHERE processed_at IS NOT NULL";
        Task<int> exit = worker.WaitForExitAsync(token);
        while (!exit.IsCompleted && await proof.CountAsync(processed, token) == 0)
            await Task.WhenAny(exit, Task.Delay(100, token));

        if (fault == "none")
        {
            Assert.False(exit.IsCompleted, worker.Output);
            await worker.StopAsync(token);
            Assert.Equal(1, await proof.CountAsync(processed, token));
            return;
        }

        Assert.True(exit.IsCompleted, "The host started and processed the retained reply.");
        Assert.NotEqual(0, await exit);
        Assert.Equal(0, await proof.CountAsync(processed, token));
    }

    // Setup on storage without the Sales tables creates nothing; after module setup the same
    // command succeeds, so the refusal comes from the missing tables.
    [Fact(Timeout = 60_000)]
    public async Task SetupRefusesEmptyStorageWithoutCreatingSchemaOrTheRuntimeLogin()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        string setup = await postgres.CreateDatabaseAsync(token);
        var runtime = new NpgsqlConnectionStringBuilder(setup)
        {
            Username = "absent_" + Guid.NewGuid().ToString("N"),
            Password = "not-created",
        };
        var environment = new Dictionary<string, string>
        {
            ["ConnectionStrings__SalesRepliesSetup"] = setup,
            ["ConnectionStrings__SalesReplies"] = runtime.ConnectionString,
        };
        await using (
            var refused = new ChildHost(
                typeof(WorkflowComposition).Assembly,
                environment,
                "--role",
                "setup-sales-replies"
            )
        )
        {
            Assert.NotEqual(0, await refused.WaitForExitAsync(token));
        }

        Assert.Equal((false, false), await StateAsync());
        await SalesStorage.MigrateAsync(setup, token);
        await using var provisioned = new ChildHost(
            typeof(WorkflowComposition).Assembly,
            environment,
            "--role",
            "setup-sales-replies"
        );
        Assert.True(await provisioned.WaitForExitAsync(token) == 0, provisioned.Output);
        Assert.Equal((true, true), await StateAsync());

        async Task<(bool Schema, bool Login)> StateAsync()
        {
            await using var connection = new NpgsqlConnection(setup);
            await connection.OpenAsync(token);
            await using var command = new NpgsqlCommand(
                "SELECT EXISTS (SELECT 1 FROM pg_namespace WHERE nspname = 'sales'), EXISTS (SELECT 1 FROM pg_roles WHERE rolname = @runtime)",
                connection
            );
            command.Parameters.AddWithValue("runtime", runtime.Username!);
            await using var reader = await command.ExecuteReaderAsync(token);
            Assert.True(await reader.ReadAsync(token));
            return (reader.GetBoolean(0), reader.GetBoolean(1));
        }
    }
}
