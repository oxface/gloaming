using System.Diagnostics;

namespace Gloaming.Messaging.TransportAuthoring;

/// <summary>Chooses what a transport's envelope mapping writes for a message.</summary>
public static class OutgoingEnvelope
{
    /// <summary>Returns the trace context to write: the publishing activity's when there is one, and
    /// otherwise the message's.</summary>
    /// <remarks>
    /// The parent and the state always come from the same source, so the activity's parent is never
    /// written with the message's state. A value of the activity is returned as it is, also one that
    /// is not in W3C form, which <see cref="IncomingMessage"/> omits on the receiving side.
    /// </remarks>
    /// <param name="message">The message to publish.</param>
    /// <param name="activity">The activity that publishes, or null.</param>
    /// <returns>The parent and its state.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="message"/> is null.</exception>
    public static OutgoingTraceContext TraceContext(OutgoingMessage message, Activity? activity)
    {
        ArgumentNullException.ThrowIfNull(message);

        return activity is null
            ? new(message.TraceParent, message.TraceState)
            : new(activity.Id, activity.TraceStateString);
    }
}
