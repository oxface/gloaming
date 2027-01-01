using Gloaming.Messaging.WorkflowBehaviour;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.Messaging.SqlServer.IntegrationTests;

// A workflow's start and turn decide on a changed-row count too, beside a trigger of the consumer's
// that returns a result set.
public sealed class SqlServerWorkflowTriggerTests(SqlServerFixture sqlServer)
    : WorkflowSuite(new SqlServerWorkflowHarness(sqlServer))
{
    [Fact]
    public async Task Start_BesideATriggerThatReturnsARow_SendsItsRequest()
    {
        var connection = await Database();
        await CreateReturningTriggerAsync(connection, "INSERT");
        var methods = new WorkspaceMethods();

        var started = await Start(connection, methods, new(Guid.NewGuid()));

        await AssertStored(connection, methods, started.Key, started, 1);
    }

    [Fact]
    public async Task Turn_BesideATriggerThatReturnsARow_StoresItsProgress()
    {
        var connection = await Database();
        var methods = new WorkspaceMethods();
        var started = await Start(connection, methods, new(Guid.NewGuid()));
        await CreateReturningTriggerAsync(connection, "UPDATE");

        var next = await Continue(connection, methods, started, true);

        await AssertStored(connection, methods, started.Key, next, 2);
    }

    [Fact]
    public async Task Retention_BesideATriggerThatReturnsARow_ReturnsTheDeletedCount()
    {
        var connection = await Database();
        var old = new DateTimeOffset(2001, 1, 1, 0, 0, 0, TimeSpan.Zero);
        await Complete(connection, new(Guid.NewGuid()), old);
        await Complete(connection, new(Guid.NewGuid()), old);
        await CreateReturningTriggerAsync(connection, "DELETE");

        await using var database = Provider.Connect(connection);
        await database.OpenAsync(Token);
        await using var transaction = await database.BeginTransactionAsync(Token);

        Assert.Equal(
            2,
            await Retention()
                .DeleteCompletedBatchAsync(transaction, "workspace", old.AddDays(1), 10, Token)
        );
    }

    // The returned 0 is what a statement that changed nothing counts.
    private async Task CreateReturningTriggerAsync(string connection, string statement)
    {
        await using var database = Provider.Connect(connection);
        await database.OpenAsync(Token);
        await using var command = database.CreateCommand();
        command.CommandText = $"""
            CREATE TRIGGER {Processes.Schema}.returns_on_{statement}
            ON {Provider.Table(Processes.Schema, Processes.Name)}
            AFTER {statement}
            AS BEGIN SET NOCOUNT ON; SELECT 0; END
            """;
        await command.ExecuteNonQueryAsync(Token);
    }
}
