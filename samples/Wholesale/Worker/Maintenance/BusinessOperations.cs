using System.Text.Json;
using Gloaming.ActorIdentity;
using Gloaming.Samples.Wholesale.Inventory;
using Gloaming.Samples.Wholesale.Inventory.Contracts;
using Gloaming.Samples.Wholesale.ServiceDefaults;
using Gloaming.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Samples.Wholesale.Worker.Maintenance;

// Trusted local operator entry. OS/database access is its admission boundary; it does not impersonate a human.
public static class BusinessOperations
{
    private const string ReadOperation = "read";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static async Task<int> RunAsync(
        IConfiguration configuration,
        CancellationToken cancellationToken
    )
    {
        var options = WorkerOptions.Bind(configuration);
        string organization = WorkerOptions.Require(
            options.Organization,
            nameof(options.Organization)
        );
        string operation = WorkerOptions.Require(options.Operation, nameof(options.Operation));
        string connection = options.ConnectionStrings.RequireInventory();
        // Runs on the worker's restricted Inventory login, verified before any business work.
        HostCredentials.RequireOnly(configuration, "Inventory operations", "Inventory");

        bool reads = operation == ReadOperation;
        Guid id = reads ? WorkerOptions.Require<Guid>(options.Id, nameof(options.Id)) : default;
        string input = reads ? "" : WorkerOptions.Require(options.Input, nameof(options.Input));
        await WorkerLogins.VerifyInventoryAsync(connection, cancellationToken);

        await using var provider = BuildServices(connection);
        await using var scope = provider.CreateAsyncScope();
        var services = scope.ServiceProvider;
        services
            .GetRequiredService<ITenantContextInitializer>()
            .Initialize(TenantContext.ForTenant(new TenantId(organization)));
        services
            .GetRequiredService<IActorContextInitializer>()
            .Initialize(new(Actor.System(new ActorId("wholesale.operations"))));
        // Runtime never migrates/seeds/resets storage. Provision module migrations separately.
        return reads
            ? await ReadAsync(services, id, cancellationToken)
            : await WriteAsync(services, operation, input, cancellationToken);
    }

    private static ServiceProvider BuildServices(string connection)
    {
        var services = new ServiceCollection();
        services.AddTenantContext();
        services.AddActorContext();
        services.AddInventoryDatabase(connection);
        services.AddStockPositionCommands();
        services.AddStockPositionQueries();

        return services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );
    }

    private static async Task<int> ReadAsync(
        IServiceProvider services,
        Guid id,
        CancellationToken cancellationToken
    )
    {
        var current = await services
            .GetRequiredService<IStockPositionQueries>()
            .ReadCurrentAsync(id, cancellationToken);
        Console.WriteLine(JsonSerializer.Serialize(current, Json));
        return current is null ? 2 : 0;
    }

    private static async Task<int> WriteAsync(
        IServiceProvider services,
        string operation,
        string inputPath,
        CancellationToken cancellationToken
    )
    {
        var database = services.GetRequiredService<InventoryDbContext>();
        using var input = JsonDocument.Parse(
            await File.ReadAllTextAsync(inputPath, cancellationToken)
        );
        await using var transaction = await database.Database.BeginTransactionAsync(
            cancellationToken
        );
        var commands = services.GetRequiredService<IStockPositionCommands>();
        var result = operation switch
        {
            "open" => await commands.OpenAsync(Read<OpenStockPosition>(input), cancellationToken),
            "receive" => await commands.ReceiveAsync(Read<ReceiveStock>(input), cancellationToken),
            "issue" => await commands.IssueAsync(Read<IssueStock>(input), cancellationToken),
            _ => throw new ArgumentException(
                "Inventory operations are open, receive, issue and read."
            ),
        };
        bool changed = result is StockPositionChangeResult.Changed;

        if (changed)
        {
            await database.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }

        Console.WriteLine(
            JsonSerializer.Serialize(
                new
                {
                    committed = changed,
                    outcome = result.GetType().Name,
                    result,
                },
                Json
            )
        );
        return changed ? 0 : 2;
    }

    private static T Read<T>(JsonDocument input)
        where T : class =>
        input.RootElement.Deserialize<T>(Json)
        ?? throw new JsonException("Input must not be null.");
}
