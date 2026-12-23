using System.Text.Json;
using Gloaming.ActorIdentity;
using Gloaming.Samples.Wholesale.Sales.Contracts;
using Gloaming.Tenancy;
using Microsoft.Extensions.DependencyInjection;
using Command = System.Func<
    Gloaming.Samples.Wholesale.Sales.Contracts.IStockReservationOrders,
    System.Threading.CancellationToken,
    System.Threading.Tasks.Task<Gloaming.Samples.Wholesale.Sales.Contracts.StockReservationOrder?>
>;

namespace Gloaming.Samples.Wholesale.Worker;

// The reservation saga's operator commands, shared by both transports. Each one reads its values
// when it is selected, before any connection, and returns the call to make later.
internal static class ReservationOrderCommands
{
    internal static Command Start(WorkerOptions options, decimal defaultQuantity)
    {
        var request = new StartStockReservationOrder(
            WorkerOptions.Require<Guid>(options.OrderId, nameof(options.OrderId)),
            new(
                WorkerOptions.Require<Guid>(options.FirstStockId, nameof(options.FirstStockId)),
                WorkerOptions.Require<long>(options.FirstVersion, nameof(options.FirstVersion)),
                Quantity(options.FirstQuantity, defaultQuantity, nameof(options.FirstQuantity))
            ),
            new(
                WorkerOptions.Require<Guid>(options.SecondStockId, nameof(options.SecondStockId)),
                WorkerOptions.Require<long>(options.SecondVersion, nameof(options.SecondVersion)),
                Quantity(options.SecondQuantity, defaultQuantity, nameof(options.SecondQuantity))
            )
        );
        return async (orders, token) => await orders.StartAsync(request, token);
    }

    internal static Command Read(WorkerOptions options)
    {
        Guid order = WorkerOptions.Require<Guid>(options.OrderId, nameof(options.OrderId));
        return (orders, token) => orders.ReadAsync(order, token);
    }

    internal static Command RetryCompensation(WorkerOptions options)
    {
        Guid order = WorkerOptions.Require<Guid>(options.OrderId, nameof(options.OrderId));
        Guid operation = WorkerOptions.Require<Guid>(
            options.OperationId,
            nameof(options.OperationId)
        );
        return async (orders, token) =>
            await orders.RetryCompensationAsync(order, operation, token);
    }

    // An absent quantity takes the transport's default; a blank one is refused.
    private static decimal Quantity(string? value, decimal defaultQuantity, string key) =>
        value is null ? defaultQuantity : WorkerOptions.Require<decimal>(value, key);

    // Runs one command as the given system actor in its Organization and prints the order.
    internal static async Task RunAsync(
        IServiceProvider services,
        TenantId organization,
        string actor,
        Command command,
        CancellationToken cancellationToken
    )
    {
        await using var scope = services.CreateAsyncScope();
        scope
            .ServiceProvider.GetRequiredService<ITenantContextInitializer>()
            .Initialize(TenantContext.ForTenant(organization));
        scope
            .ServiceProvider.GetRequiredService<IActorContextInitializer>()
            .Initialize(new ActorContext(Actor.System(new ActorId(actor))));
        var orders = scope.ServiceProvider.GetRequiredService<IStockReservationOrders>();
        Console.WriteLine(JsonSerializer.Serialize(await command(orders, cancellationToken)));
    }
}
