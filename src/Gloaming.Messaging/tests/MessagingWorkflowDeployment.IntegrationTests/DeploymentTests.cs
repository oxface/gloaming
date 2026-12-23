using System.Reflection;
using System.Text.Json;
using Gloaming.Tests.Infrastructure;
using Npgsql;
using WorkflowHost = Gloaming.Messaging.WorkflowDeploymentProof.Application;

namespace Gloaming.Messaging.WorkflowDeployment.IntegrationTests;

// Each command builds a fresh provider over the same stored workflow rows. Only the killed turn
// needs a separate process: the kill interrupts the step's transaction, which the processing
// step's caller begins through the context and commits after the step.
public sealed class DeploymentTests(PostgreSqlFixture postgres) : IClassFixture<PostgreSqlFixture>
{
    private const string Key = "84179010-ce2a-4085-87f5-806c71b14a65";

    [Fact]
    public async Task StoredWorkflow_ContinuedByFreshProviders_KeepsItsInputAndRequestAndCompletes()
    {
        using var deadline = Deadline();
        var token = deadline.Token;
        var connection = await Setup(token);
        var before = await Capture(connection, token);
        using (var input = JsonDocument.Parse(File.ReadAllText(Fixture("input-v1.json"))))
            Assert.True(
                JsonElement.DeepEquals(input.RootElement, JsonElement.Parse(before.InitialInput))
            );
        Assert.Equal(1, before.Version);
        await Receive(connection);
        var admitted = await Capture(connection, token);
        Assert.Equal(0, admitted.Processed);
        using var literalReply = JsonDocument.Parse(File.ReadAllText(Fixture("reply-v1.json")));
        var retainedReply = JsonSerializer
            .Deserialize<JsonElement>(admitted.InboxEnvelope)[0]
            .GetProperty("payload");
        Assert.True(JsonElement.DeepEquals(literalReply.RootElement, retainedReply));

        // An equal start from a later command leaves every stored row unchanged.
        await Run(connection, "start", Key, Fixture("input-v1.json"));
        Assert.Equal(admitted, await Capture(connection, token));
        await Run(connection, "process");
        var paused = await Capture(connection, token);
        Assert.Equal(2, paused.Version);
        Assert.Equal("awaiting-approval", paused.State.GetProperty("phase").GetString());
        Assert.Equal(admitted.InitialInput, paused.InitialInput);
        Assert.Equal(admitted.Outbox, paused.Outbox);
        Assert.Equal(admitted.InboxEnvelope, paused.InboxEnvelope);
        Assert.Equal(1, paused.Processed);

        await Run(connection, "signal", Key);
        var completed = await Capture(connection, token);
        Assert.Equal(3, completed.Version);
        Assert.Equal("ready", completed.State.GetProperty("phase").GetString());
        // Retained completions STILL require their definition: a version-2 read is refused.
        await Run(connection, "read", Key, mode: "incompatible", expectedExit: 10);
        Assert.Equal(completed, await Capture(connection, token));
    }

    [Theory]
    [InlineData("incompatible")]
    [InlineData("missing-binding")]
    [InlineData("wire-break")]
    public async Task RetainedReply_FailedByABadDeployment_IsProcessedLaterByCompatibleCode(
        string mode
    )
    {
        using var deadline = Deadline();
        var token = deadline.Token;
        var connection = await Setup(token);
        await Receive(connection);
        var original = await Capture(connection, token);
        // A same-version read cannot discover missing method bindings or changed wire contracts.
        await Run(
            connection,
            "read",
            Key,
            mode: mode,
            expectedExit: mode == "incompatible" ? 10 : 0
        );
        await Run(connection, "process", mode: mode, expectedExit: 10);
        var rejected = await Capture(connection, token);
        Assert.Equal(original.Process, rejected.Process);
        Assert.Equal(original.Outbox, rejected.Outbox);
        Assert.Equal(original.InboxEnvelope, rejected.InboxEnvelope);
        Assert.Equal(0, rejected.Processed);
        Assert.Equal(1, rejected.Failures);

        // Compatible code processes the retained reply once its retry delay has passed.
        var recovered = rejected;
        while (recovered.Processed == 0)
        {
            await Run(connection, "process");
            recovered = await Capture(connection, token);
        }

        Assert.Equal(2, recovered.Version);
        Assert.Equal(original.InitialInput, recovered.InitialInput);
        Assert.Equal(original.InboxEnvelope, recovered.InboxEnvelope);
    }

    [Fact]
    public async Task Turn_KilledBeforeCommit_StoresNothingAndTheReplyIsProcessedByAnotherProcess()
    {
        using var deadline = Deadline();
        var token = deadline.Token;
        var connection = await Setup(token);
        await Receive(connection);
        var original = await Capture(connection, token);
        // Pin every toggle Main reads, so the child never inherits the developer's settings.
        var environment = new Dictionary<string, string>
        {
            ["WORKFLOW_DEPLOYMENT_CONNECTION"] = connection,
            ["WORKFLOW_DEPLOYMENT_MODE"] = "compatible",
            ["WORKFLOW_DEPLOYMENT_PAUSE_AFTER_SAVE"] = "true",
        };
        await using (var killed = new ChildHost(Host, environment, "process"))
        {
            await killed.WaitForOutputAsync("TURN_SAVED_BEFORE_COMMIT", token);
            Assert.Equal(original, await Capture(connection, token));
            await killed.KillAsync(token);
        }

        Assert.Equal(original, await Capture(connection, token));
        await Run(connection, "process");
        var recovered = await Capture(connection, token);
        Assert.Equal(2, recovered.Version);
        Assert.Equal(1, recovered.Processed);
        Assert.Equal(original.InboxEnvelope, recovered.InboxEnvelope);
        Assert.Equal(original.Outbox, recovered.Outbox);
    }

    private static Assembly Host => typeof(WorkflowHost).Assembly;

    private static CancellationTokenSource Deadline()
    {
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken
        );
        deadline.CancelAfter(TimeSpan.FromSeconds(90));
        return deadline;
    }

    private async Task<string> Setup(CancellationToken token)
    {
        var connection = await postgres.CreateDatabaseAsync(token);
        await Run(connection, "setup");
        await Run(connection, "start", Key, Fixture("input-v1.json"));
        return connection;
    }

    private static string Fixture(string name) =>
        Path.Combine(AppContext.BaseDirectory, "fixtures", name);

    private static async Task Run(
        string connection,
        string action,
        string? key = null,
        string? input = null,
        string? delivery = null,
        string mode = "compatible",
        int expectedExit = 0
    )
    {
        var arguments = new[] { action, key, input, delivery }.OfType<string>().ToArray();
        Assert.Equal(expectedExit, await WorkflowHost.RunAsync(connection, mode, arguments));
    }

    private static Task Receive(string connection) =>
        Run(connection, "receive", Key, Fixture("reply-v1.json"), Guid.NewGuid().ToString("D"));

    private sealed record Observation(
        string Process,
        string Outbox,
        string InboxEnvelope,
        long Processed,
        long Failures
    )
    {
        private JsonElement Row => JsonSerializer.Deserialize<JsonElement>(Process);
        internal long Version => Row.GetProperty("version").GetInt64();
        internal string InitialInput => Row.GetProperty("initial_input").GetRawText();
        internal JsonElement State => Row.GetProperty("state");
    }

    private static async Task<Observation> Capture(string connectionString, CancellationToken token)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(token);
        await using var command = new NpgsqlCommand(
            """
            SELECT
              (SELECT to_jsonb(p)::text FROM exports.processes p),
              (SELECT jsonb_agg(to_jsonb(o) ORDER BY message_id)::text FROM exports.outgoing o),
              (SELECT COALESCE(jsonb_agg(jsonb_build_object(
                'subscription', subscription_key, 'producer', producer_key, 'id', message_id,
                'receipt', receipt_id, 'alias', message_name, 'schema', schema_version,
                'payload', payload, 'tenant', tenant_key, 'correlation', correlation_id,
                'causation', causation_id, 'received', received_at
              ) ORDER BY message_id), '[]'::jsonb)::text FROM exports.incoming),
              (SELECT count(*) FROM exports.incoming WHERE processed_at IS NOT NULL),
              (SELECT COALESCE(sum(failure_count), 0)::bigint FROM exports.incoming)
            """,
            connection
        );
        await using var reader = await command.ExecuteReaderAsync(token);
        Assert.True(await reader.ReadAsync(token));
        return new(
            reader.GetString(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetInt64(3),
            reader.GetInt64(4)
        );
    }
}
