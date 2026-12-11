using System.Text.Json;
using Gloaming.Events.Serialization;
using Gloaming.Messaging;
using Gloaming.Samples.Wholesale.Access.Contracts;
using Gloaming.Samples.Wholesale.Inventory.Contracts;

namespace Gloaming.Samples.Wholesale.Inventory;

/// <summary>Producer/Organization admission and explicit integration codec; not sender authentication.</summary>
public static class StockIssueMessageAdmission
{
    public const string Subscription = "inventory.issue-stock";
    public const string Producer = "demo.stock-commands";
    public const string SalesProducer = "sales";
    private static readonly JsonEventCodec<IssueStockV1> Codec = new(
        new JsonSerializerOptions(JsonSerializerDefaults.Web),
        [EventRegistration<IssueStockV1>.For<IssueStockV1>(Subscription, 1)]
    );

    public static IssueStockV1 Validate(
        IncomingMessage message,
        AdmittedOrganizations organizations
    )
    {
        // The host owns broker permissions, binds the producer identity and configures the
        // admitted Organizations.
        if (
            message.ProducerKey is not (Producer or SalesProducer)
            || !organizations.Admits(message.TenantKey)
        )
            throw new InvalidDataException(
                "The stock command producer/Organization is not admitted."
            );

        var command = Codec.Deserialize(
            message.MessageName,
            message.SchemaVersion,
            message.Payload
        );
        if (
            command.StockPositionId == Guid.Empty
            || command.ExpectedVersion < 1
            || command.Quantity <= 0
        )
            throw new InvalidDataException(
                "The stock command needs an identity, observed version and positive quantity."
            );

        return command;
    }
}
