using System.Text.Json;
using Gloaming.Messaging;
using Gloaming.Samples.Wholesale.Inventory.Contracts;

namespace Gloaming.Samples.Wholesale.Worker.Local.Delivery;

internal static class ReservationHandoff
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal static ReservationDelivery Metadata(OutgoingMessage message)
    {
        if (
            message.SchemaVersion != 1
            || string.IsNullOrWhiteSpace(message.TenantKey)
            || !Guid.TryParseExact(message.CorrelationId, "D", out Guid order)
            || order == Guid.Empty
        )
            throw new InvalidDataException("The local reservation delivery metadata is invalid.");

        Guid? cause = null;
        if (message.CausationId is not null)
        {
            if (!Guid.TryParseExact(message.CausationId, "D", out Guid id) || id == Guid.Empty)
                throw new InvalidDataException("The reservation cause is invalid.");

            cause = id;
        }

        return new(
            message.MessageId,
            message.TenantKey,
            order,
            cause,
            message.TraceParent,
            message.TraceState
        );
    }

    internal static T Read<T>(OutgoingMessage message) =>
        message.Payload.Deserialize<T>(Json)
        ?? throw new InvalidDataException("The reservation payload is missing.");
}
