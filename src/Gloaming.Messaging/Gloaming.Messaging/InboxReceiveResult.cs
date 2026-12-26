namespace Gloaming.Messaging;

/// <summary>Provisional intake outcome; neither value proves the caller's transaction committed.</summary>
public enum InboxReceiveResult
{
    /// <summary>This transaction inserted retained work.</summary>
    Queued = 1,

    /// <summary>Equivalent retained work already exists, pending or completed.</summary>
    AlreadyReceived = 2,
}
