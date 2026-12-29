namespace Gloaming.Messaging.TransportAuthoring;

/// <summary>The trace context that a transport's envelope mapping writes for a message.</summary>
/// <param name="TraceParent">The trace parent, or null when there is none to write.</param>
/// <param name="TraceState">The trace state of that parent, or null when it has none.</param>
public sealed record OutgoingTraceContext(string? TraceParent, string? TraceState);
