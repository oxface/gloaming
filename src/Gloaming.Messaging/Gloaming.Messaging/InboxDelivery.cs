using System.Data.Common;

namespace Gloaming.Messaging;

/// <summary>One stored delivery as an inbox handler receives it.</summary>
/// <param name="Message">The rebuilt envelope; its metadata grants no authority.</param>
/// <param name="Transaction">The processing step's transaction, which the handler's local effects
/// join, so that they are committed or rolled back with the delivery's completion or failure
/// record.</param>
public sealed record InboxDelivery(IncomingMessage Message, DbTransaction Transaction);
