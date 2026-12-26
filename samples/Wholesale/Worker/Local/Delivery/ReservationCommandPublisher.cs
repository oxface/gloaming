using Gloaming.Messaging;
using Gloaming.Samples.Wholesale.Inventory.Contracts;

namespace Gloaming.Samples.Wholesale.Worker.Local.Delivery;

// Relay code depends only on public Contracts. It never executes a business decision or opens a receiver context.
public sealed class ReservationCommandPublisher(IStockReservationIntake intake) : IMessagePublisher
{
    public Task PublishAsync(OutgoingMessage message, CancellationToken cancellationToken)
    {
        var delivery = ReservationHandoff.Metadata(message);
        return (message.RouteKey, message.MessageName) switch
        {
            (ReservationRoutes.ReserveStock, ReservationRoutes.ReserveStock) => intake.ReceiveAsync(
                delivery,
                ReservationHandoff.Read<ReserveStockV1>(message),
                cancellationToken
            ),
            (ReservationRoutes.ReleaseReservation, ReservationRoutes.ReleaseReservation) =>
                intake.ReceiveAsync(
                    delivery,
                    ReservationHandoff.Read<ReleaseStockReservationV1>(message),
                    cancellationToken
                ),
            _ => throw new InvalidDataException(
                "The local reservation command route is unsupported."
            ),
        };
    }
}
