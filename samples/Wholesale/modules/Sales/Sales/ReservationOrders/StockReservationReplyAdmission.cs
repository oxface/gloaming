using System.Text.Json;
using Gloaming.Events.Serialization;
using Gloaming.Messaging;
using Gloaming.Samples.Wholesale.Access.Contracts;
using Gloaming.Samples.Wholesale.Inventory.Contracts;

namespace Gloaming.Samples.Wholesale.Sales;

/// <summary>Inventory reservation outcomes admitted to the Sales-owned process lane.</summary>
public static class StockReservationReplyAdmission
{
    public const string Subscription = "sales.reservation-outcomes";
    public const string WorkerActor = "sales.reservation-worker";
    private static readonly JsonEventCodec<object> Codec = new(
        new JsonSerializerOptions(JsonSerializerDefaults.Web),
        [
            EventRegistration<object>.For<StockReservationDecidedV1>(
                "inventory.reservation-decided",
                1
            ),
            EventRegistration<object>.For<StockReservationReleasedV1>(
                "inventory.reservation-released",
                1
            ),
        ]
    );

    public static void Validate(IncomingMessage message, AdmittedOrganizations organizations) =>
        _ = Decode(message, organizations);

    internal static object Decode(IncomingMessage message, AdmittedOrganizations organizations)
    {
        if (
            message.ProducerKey != "inventory"
            || !organizations.Admits(message.TenantKey)
            || !Guid.TryParseExact(message.CorrelationId, "D", out Guid orderId)
            || orderId == Guid.Empty
            || !Guid.TryParseExact(message.CausationId, "D", out Guid commandId)
            || commandId == Guid.Empty
        )
            throw new InvalidDataException("Reservation outcome metadata is invalid.");

        var outcome = Codec.Deserialize(
            message.MessageName,
            message.SchemaVersion,
            message.Payload
        );
        bool valid = outcome switch
        {
            StockReservationDecidedV1 reserve => reserve.ReservationId != Guid.Empty
                && reserve.StockPositionId != Guid.Empty
                && reserve.ExpectedVersion >= 1
                && reserve.Quantity > 0
                && Enum.IsDefined(reserve.Decision),
            StockReservationReleasedV1 release => release.ReservationId != Guid.Empty
                && Enum.IsDefined(release.Decision),
            _ => false,
        };
        if (!valid)
            throw new InvalidDataException("Reservation outcome fields are invalid.");

        return outcome;
    }
}
