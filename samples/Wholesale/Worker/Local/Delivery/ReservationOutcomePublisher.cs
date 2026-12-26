using Gloaming.Messaging;
using Gloaming.Samples.Wholesale.Inventory.Contracts;
using Gloaming.Samples.Wholesale.Sales.Contracts;

namespace Gloaming.Samples.Wholesale.Worker.Local.Delivery;

public sealed class ReservationOutcomePublisher(IStockReservationOutcomeIntake intake)
    : IMessagePublisher
{
    public Task PublishAsync(OutgoingMessage message, CancellationToken cancellationToken)
    {
        var delivery = ReservationHandoff.Metadata(message);
        if (message.RouteKey != ReservationRoutes.ReservationOutcomes)
            throw new InvalidDataException("The local reservation outcome route is unsupported.");

        return message.MessageName switch
        {
            "inventory.reservation-decided" => intake.ReceiveAsync(
                delivery,
                ReservationHandoff.Read<StockReservationDecidedV1>(message),
                cancellationToken
            ),
            "inventory.reservation-released" => intake.ReceiveAsync(
                delivery,
                ReservationHandoff.Read<StockReservationReleasedV1>(message),
                cancellationToken
            ),
            _ => throw new InvalidDataException(
                "The local reservation outcome alias is unsupported."
            ),
        };
    }
}
