namespace Gloaming.Messaging.SqlServer.IntegrationTests;

public sealed partial class SqlServerWorkflowBehaviour
{
    // nvarchar and ISJSON accept half a surrogate pair, which .NET cannot read as JSON text and
    // reports as ArgumentException.
    [Theory]
    [InlineData("read", "state")]
    [InlineData("start", "initial_input")]
    [InlineData("reply", "operations")]
    public async Task StoredWorkflow_WithAnUnpairedSurrogate_IsRejectedAsCorruptNamingTheWorkflow(
        string call,
        string column
    ) =>
        Assert.IsAssignableFrom<ArgumentException>(
            await UnreadableAsync(call, column, "N'[\"' + NCHAR(0xD800) + N'\"]'")
        );
}
