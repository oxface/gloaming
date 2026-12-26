using Gloaming.Messaging.TestSupport;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Messaging.Delivery.IntegrationTests.Rendering;

internal static class RenderingSteps
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    internal static async Task<InboxProcessingResult> ProcessAsync(IServiceProvider services)
    {
        await using var scope = services.CreateAsyncScope();
        return await scope.ServiceProvider.ProcessNextAsync<RenderDbContext>(
            RenderExportHandler.Subscription,
            Token
        );
    }

    internal static async Task SqlAsync(string connection, string sql)
    {
        await using var database = new Npgsql.NpgsqlConnection(connection);
        await database.OpenAsync(Token);
        await using var command = new Npgsql.NpgsqlCommand(sql, database);
        await command.ExecuteNonQueryAsync(Token);
    }
}
