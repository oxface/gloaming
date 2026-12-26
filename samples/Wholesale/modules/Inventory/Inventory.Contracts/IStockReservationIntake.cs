namespace Gloaming.Samples.Wholesale.Inventory.Contracts;

/// <summary>Durable Sales-to-Inventory intake. Completion means committed receipt, not a reservation decision.</summary>
public interface IStockReservationIntake
{
    Task ReceiveAsync(
        ReservationDelivery delivery,
        ReserveStockV1 command,
        CancellationToken cancellationToken
    );
    Task ReceiveAsync(
        ReservationDelivery delivery,
        ReleaseStockReservationV1 command,
        CancellationToken cancellationToken
    );
}
