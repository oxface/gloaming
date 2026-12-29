using Gloaming.ActorIdentity;
using Gloaming.CommandReceipts;
using Gloaming.Messaging;
using Gloaming.Samples.Wholesale.Access.Contracts;
using Gloaming.Samples.Wholesale.Sales.Contracts;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using OrderView = Gloaming.Samples.Wholesale.Sales.Contracts.StockReservationOrder;

namespace Gloaming.Samples.Wholesale.Sales.ReservationOrders;

internal sealed class StockReservationOrders(
    AdmittedOrganizations organizations,
    SalesDbContext database,
    IActorContextAccessor actor,
    IWorkflow<StartStockReservationOrder, ReservationState> workflow,
    [FromKeyedServices(typeof(SalesDbContext))] CommandReceiptStore receipts
) : IStockReservationOrders
{
    public async Task<OrderView> StartAsync(
        StartStockReservationOrder request,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentOutOfRangeException.ThrowIfEqual(request.OrderId, Guid.Empty);
        ValidateLine(request.First);
        ValidateLine(request.Second);
        ArgumentOutOfRangeException.ThrowIfEqual(
            request.First.StockPositionId,
            request.Second.StockPositionId
        );

        RequireCaller();

        await using var transaction = await database.Database.BeginTransactionAsync(
            cancellationToken
        );
        var snapshot = await workflow.StartAsync(
            transaction.GetDbTransaction(),
            new(request.OrderId, database.RequiredOrganizationKey),
            request,
            cancellationToken
        );
        await transaction.CommitAsync(cancellationToken);
        return ReservationState.Read(snapshot);
    }

    public async Task<OrderView?> ReadAsync(Guid orderId, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(orderId, Guid.Empty);

        await using var transaction = await database.Database.BeginTransactionAsync(
            cancellationToken
        );
        var snapshot = await workflow.ReadAsync(
            transaction.GetDbTransaction(),
            new(orderId, database.RequiredOrganizationKey),
            cancellationToken
        );
        return snapshot is null ? null : ReservationState.Read(snapshot);
    }

    public async Task<OrderView> RetryCompensationAsync(
        Guid orderId,
        Guid operationId,
        CancellationToken cancellationToken
    )
    {
        ArgumentOutOfRangeException.ThrowIfEqual(orderId, Guid.Empty);

        RequireCaller();

        await using var transaction = await database.Database.BeginTransactionAsync(
            cancellationToken
        );
        const string operation = "retry-reservation-compensation";
        string input = SalesCommandReceipts.Input(new { OrderId = orderId });
        var receipt = await SalesCommandReceipts.AcquireAsync<OrderView>(
            receipts,
            database,
            operation,
            operationId,
            input,
            cancellationToken
        );
        if (receipt.Result is { } retained)
            return retained;

        var snapshot = await workflow.SignalAsync(
            transaction.GetDbTransaction(),
            new(orderId, database.RequiredOrganizationKey),
            new RetryReservationRelease(),
            cancellationToken
        );
        var result = ReservationState.Read(snapshot);
        await receipt.RetainAsync(result, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    private void RequireCaller()
    {
        if (
            !organizations.Admits(database.RequiredOrganizationKey)
            || actor.Current.Actor.Kind == ActorKind.Anonymous
        )
            throw new InvalidOperationException(
                "Reservation orders require an admitted Organization and actor."
            );
    }

    private static void ValidateLine(StockReservationLine line)
    {
        ArgumentNullException.ThrowIfNull(line);
        ArgumentOutOfRangeException.ThrowIfEqual(line.StockPositionId, Guid.Empty);
        ArgumentOutOfRangeException.ThrowIfLessThan(line.ExpectedVersion, 1);
        ArgumentOutOfRangeException.ThrowIfEqual(line.ExpectedVersion, long.MaxValue);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(line.Quantity);
    }
}
