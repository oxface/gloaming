using Microsoft.Extensions.Logging;

namespace Gloaming.Messaging;

// What the dispatcher and the processing step log for a failure that they return as a result.
internal static partial class AttemptLog
{
    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "Message {MessageId} {Operation} attempt failed."
    )]
    internal static partial void AttemptFailed(
        ILogger logger,
        string operation,
        Guid messageId,
        Exception failure
    );

    // Takes the exception's type alone: its message can quote the stored value. A dispatcher whose
    // claim was lost meanwhile has not dead-lettered the row.
    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "Message {MessageId} {Operation} attempt failed: its stored envelope is unreadable ({FailureType}). Dead-lettered: {DeadLettered}."
    )]
    internal static partial void EnvelopeUnreadable(
        ILogger logger,
        string operation,
        Guid messageId,
        string? failureType,
        bool deadLettered
    );

    // A telemetry listener threw before the handler of one delivery of a batch, whose other
    // deliveries went on.
    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "A telemetry listener threw as the {Operation} attempt of message {MessageId} started. The attempt was not made, and nothing is recorded for the message."
    )]
    internal static partial void AttemptPrevented(
        ILogger logger,
        string operation,
        Guid messageId,
        Exception fault
    );

    // A telemetry listener threw as the span of a batch ended.
    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "A telemetry listener threw at the end of a {Operation} batch. The outcomes of its messages are unaffected."
    )]
    internal static partial void BatchDiagnosticFailed(
        ILogger logger,
        string operation,
        Exception fault
    );

    // The host's logger or a telemetry listener threw. The attempt's outcome is unaffected.
    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "A logger or telemetry listener threw during the {Operation} attempt of message {MessageId}. The attempt's outcome is unaffected."
    )]
    internal static partial void DiagnosticFailed(
        ILogger logger,
        string operation,
        Guid? messageId,
        Exception fault
    );
}
