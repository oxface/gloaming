using System.Reflection;
using Gloaming.Tests.Infrastructure;
using Npgsql;
using ReceiptApplication = Gloaming.CommandReceipts.ReceiptHost.Application;

namespace Gloaming.CommandReceipts.Tests;

public sealed class DeploymentTests(PostgreSqlFixture postgres) : IClassFixture<PostgreSqlFixture>
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static Dictionary<string, string> EnvironmentFor(string connection) =>
        new() { ["RECEIPT_DEPLOYMENT_CONNECTION"] = connection };

    [Fact]
    public async Task RetainedV1ReceiptRowReplaysAndChangedInputConflictsWithoutExecuting()
    {
        string connection = await SetupAsync();
        // Literal row retained by the first receipt implementation: V1 input comparison and result.
        await SqlAsync(
            connection,
            """
            INSERT INTO deployment.logical_actions
                (scope_key, operation, operation_id, format_version, input, result)
            VALUES ('admitted-tenant', 'publish', '7e1a0000-0000-0000-0000-000000000001', 1,
                '{"Label":"original"}', '{"label":"original"}')
            """
        );
        Guid id = Guid.Parse("7e1a0000-0000-0000-0000-000000000001");
        string replay = await RunAsync(connection, id, "original");
        Assert.Contains("REPLAY", replay, StringComparison.Ordinal);
        Assert.Contains("original", replay, StringComparison.Ordinal);
        Assert.DoesNotContain("EXECUTE", replay, StringComparison.Ordinal);
        Assert.Contains(
            "INPUT_CONFLICT",
            await RunAsync(connection, id, "changed", expectedExit: 11),
            StringComparison.Ordinal
        );
        Assert.Equal(0, await ReceiptTests.CountAsync(connection, "deployment.effects", Token));
        Assert.Equal(
            1,
            await ReceiptTests.CountAsync(connection, "deployment.logical_actions", Token)
        );
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task KilledConsumerRecoversCommittedOrRolledBackWorkInAnotherProcess(
        bool committed
    )
    {
        string connection = await SetupAsync();
        Guid id = Guid.NewGuid();
        var environment = EnvironmentFor(connection);
        environment["RECEIPT_DEPLOYMENT_PAUSE"] = committed ? "after" : "before";
        environment["RECEIPT_DEPLOYMENT_RELEASE_FILE"] = Path.Combine(
            Path.GetTempPath(),
            "unused-receipt-release-" + Guid.NewGuid().ToString("N")
        );
        await using (var old = new ChildHost(Host, environment, id.ToString("D"), "retained"))
        {
            await old.WaitForOutputAsync(committed ? "COMMITTED" : "BEFORE_COMMIT", Token);
            Assert.Equal(
                committed ? 1 : 0,
                await ReceiptTests.CountAsync(connection, "deployment.logical_actions", Token)
            );
            await old.KillAsync(Token);
        }

        string recovered = await RunAsync(connection, id, "retained");
        Assert.Contains(committed ? "REPLAY" : "EXECUTE", recovered, StringComparison.Ordinal);
        Assert.Equal(1, await ReceiptTests.CountAsync(connection, "deployment.effects", Token));
        Assert.Equal(
            1,
            await ReceiptTests.CountAsync(connection, "deployment.logical_actions", Token)
        );
    }

    [Fact]
    public async Task FrozenV1LockVectorStillCoordinatesThePublicStore()
    {
        string connection = await SetupAsync();
        await using var holder = new NpgsqlConnection(connection);
        await holder.OpenAsync(Token);
        await using var transaction = await holder.BeginTransactionAsync(Token);
        // Published v1 framing vector, calculated independently of the library implementation.
        await using var command = new NpgsqlCommand(
            "SELECT pg_advisory_xact_lock(-2187035804754743166::bigint)",
            holder,
            transaction
        );
        await command.ExecuteNonQueryAsync(Token);
        await using var child = new ChildHost(
            Host,
            EnvironmentFor(connection),
            "1d700000-0000-0000-0000-000000000001",
            "vector"
        );
        await ReceiptTests.WaitForWaiterAsync(connection, Token);
        await transaction.CommitAsync(Token);
        Assert.Equal(0, await child.WaitForExitAsync(Token));
        Assert.Contains("EXECUTE", child.Output, StringComparison.Ordinal);
    }

    private static Assembly Host => typeof(ReceiptApplication).Assembly;

    private async Task<string> SetupAsync()
    {
        string connection = await postgres.CreateDatabaseAsync(Token);
        await using var setup = new ChildHost(Host, EnvironmentFor(connection), "setup");
        Assert.Equal(0, await setup.WaitForExitAsync(Token));
        return connection;
    }

    private static async Task SqlAsync(string connection, string sql)
    {
        await using var session = new NpgsqlConnection(connection);
        await session.OpenAsync(Token);
        await using var command = new NpgsqlCommand(sql, session);
        await command.ExecuteNonQueryAsync(Token);
    }

    private static async Task<string> RunAsync(
        string connection,
        Guid id,
        string input,
        int expectedExit = 0
    )
    {
        await using var child = new ChildHost(
            Host,
            EnvironmentFor(connection),
            id.ToString("D"),
            input
        );
        Assert.Equal(expectedExit, await child.WaitForExitAsync(Token));
        return child.Output;
    }
}
