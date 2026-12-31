namespace Gloaming.Messaging;

/// <summary>A failed publication, as the failure policy receives it.</summary>
/// <remarks>The counts include this failure and are stored only if the dispatcher records
/// it.</remarks>
/// <param name="Message">The stored envelope, unchanged; its metadata grants no authority.</param>
/// <param name="Exception">The original publisher exception, or a <see cref="TimeoutException"/> wrapping it
/// when it is a cancellation, or is or contains a <see cref="System.Data.Common.DbException"/>, and publication
/// outlasted three quarters of the lease; acceptance may already have occurred.</param>
/// <param name="FailureCount">Publisher and rebuild failures over the message's lifetime, including
/// this one.</param>
/// <param name="FailuresSinceRedrive">Such failures since the latest applied operator
/// redrive.</param>
public sealed record OutboxFailure(
    OutgoingMessage Message,
    Exception Exception,
    long FailureCount,
    long FailuresSinceRedrive
)
{
    /// <summary>Names the failed publication without its envelope's content or the exception.</summary>
    /// <returns>The message ID, route key, message name, schema version and failure count.</returns>
    public override string ToString() =>
        $"{nameof(OutboxFailure)} {{ {nameof(Message.MessageId)} = {Message.MessageId}, {nameof(Message.RouteKey)} = {Message.RouteKey}, {nameof(Message.MessageName)} = {Message.MessageName}, {nameof(Message.SchemaVersion)} = {Message.SchemaVersion}, {nameof(FailureCount)} = {FailureCount} }}";
}
