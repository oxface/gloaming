using Gloaming.Messaging.Postgres;
using Gloaming.Samples.Messaging.Exports;
using Gloaming.Samples.Messaging.Rendering;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Gloaming.Samples.Messaging.Worker;

internal static class WorkerSetup
{
    internal static string Connection(IConfiguration configuration, string module) =>
        configuration.GetConnectionString(module)
        ?? throw new InvalidOperationException($"Configure ConnectionStrings:{module}.");

    internal static async Task RunAsync(
        IConfiguration configuration,
        CancellationToken cancellation
    )
    {
        await using (var exports = ExportDbContext.Create(Connection(configuration, "Exports")))
            await exports.Database.MigrateAsync(cancellation);

        await using (var rendering = RenderDbContext.Create(Connection(configuration, "Rendering")))
            await rendering.Database.MigrateAsync(cancellation);

        await using var broker = await BrokerSession.OpenAsync(
            configuration,
            createQueue: true,
            logger: null,
            cancellation
        );
        Console.WriteLine(
            "Messaging schemas and durable queue configured. No business rows seeded."
        );
    }

    // Stops a worker at startup when setup has not run, or left a table that this version of
    // Gloaming can't use. The message names every difference.
    internal static async Task RequireExportsAsync(
        string connection,
        CancellationToken cancellation
    )
    {
        await using var database = ExportDbContext.Create(connection);
        await database.Database.OpenConnectionAsync(cancellation);
        await PostgresMessagingSchema.VerifyOutboxTableAsync(
            database.Database.GetDbConnection(),
            ExportDbContext.Outbox,
            cancellation
        );
    }

    internal static async Task RequireRenderingAsync(
        string connection,
        CancellationToken cancellation
    )
    {
        await using var database = RenderDbContext.Create(connection);
        await database.Database.OpenConnectionAsync(cancellation);
        await PostgresMessagingSchema.VerifyInboxTableAsync(
            database.Database.GetDbConnection(),
            RenderDbContext.Inbox,
            cancellation
        );
        _ = await database.Set<RenderJob>().AnyAsync(cancellation);
    }
}

public sealed class WorkerAssemblyMarker;
