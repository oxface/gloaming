using System.Data.Common;

namespace Gloaming.Messaging;

/// <summary>One stored delivery as an inbox handler receives it.</summary>
/// <param name="Message">The rebuilt envelope; its metadata grants no authority.</param>
/// <param name="Transaction">The processing step's transaction, which the handler's local effects
/// join, so that they are committed or rolled back with the delivery's completion or failure
/// record.</param>
public sealed record InboxDelivery(IncomingMessage Message, DbTransaction Transaction)
{
    /// <summary>Names the delivery without its envelope's content or the transaction.</summary>
    /// <returns>The producer key, message ID and name and schema version.</returns>
    public override string ToString() =>
        $"{nameof(InboxDelivery)} {{ {nameof(Message.ProducerKey)} = {Message.ProducerKey}, {nameof(Message.MessageId)} = {Message.MessageId}, {nameof(Message.MessageName)} = {Message.MessageName}, {nameof(Message.SchemaVersion)} = {Message.SchemaVersion} }}";
}
