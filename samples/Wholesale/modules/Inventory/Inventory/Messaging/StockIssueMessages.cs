using System.Diagnostics;
using System.Text.Json;
using Gloaming.Events.Serialization;
using Gloaming.Messaging;
using Gloaming.Samples.Wholesale.Inventory.Contracts;

namespace Gloaming.Samples.Wholesale.Inventory.Messaging;

/// <summary>Consumer-owned mapping from an accepted stock issue to its versioned integration envelope.</summary>
/// <remarks>Chooses delivery identity, wire contract, routing and owner metadata; does not enqueue or publish.</remarks>
internal sealed class StockIssueMessages(
    InventoryDbContext database,
    InventoryMessageContext metadata
)
{
    // Replies answer one admitted workflow command and preserve its conversation, including
    // its deliberate absence. Direct stock commands are not requests and receive no reply.
    private static readonly JsonSerializerOptions WireJson = new(JsonSerializerDefaults.Web);
    private static readonly JsonEventCodec<StockIssueRecordedV1> Codec = new(
        WireJson,
        [
            EventRegistration<StockIssueRecordedV1>.For<StockIssueRecordedV1>(
                "inventory.stock-issue-recorded",
                1
            ),
        ]
    );

    internal OutgoingMessage StockIssueRecorded(StockPositionHistory accepted, decimal issued)
    {
        Guid messageId = Guid.NewGuid();
        string owner = database.RequiredOrganizationKey;
        var contract = new StockIssueRecordedV1(
            messageId,
            owner,
            accepted.Id,
            accepted.Version,
            issued,
            accepted.OnHand,
            accepted.RecordedAt
        );
        var encoded = Codec.Serialize(contract);
        return new(
            messageId,
            "inventory.stock-issues",
            encoded.EventName,
            encoded.SchemaVersion,
            encoded.Payload,
            owner,
            Request.CorrelationId,
            Request.MessageId.ToString(),
            Activity.Current?.Id,
            Activity.Current?.TraceStateString
        );
    }

    internal OutgoingMessage StockIssueDeclined(
        IssueStockV1 command,
        StockIssueDeclineReason reason,
        decimal? available,
        decimal? requested
    )
    {
        Guid messageId = Guid.NewGuid();
        string owner = database.RequiredOrganizationKey;
        return OutgoingMessage.FromPayload(
            messageId,
            "inventory.stock-issues",
            "inventory.stock-issue-declined",
            1,
            new StockIssueDeclinedV1(
                messageId,
                owner,
                command.StockPositionId,
                command.ExpectedVersion,
                reason,
                available,
                requested
            ),
            WireJson,
            owner,
            Request.CorrelationId,
            Request.MessageId.ToString(),
            Activity.Current?.Id,
            Activity.Current?.TraceStateString
        );
    }

    private IncomingMessage Request =>
        metadata.Message
        ?? throw new InvalidOperationException(
            "A stock-issue reply requires an admitted workflow command."
        );
}
