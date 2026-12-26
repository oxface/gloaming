namespace Gloaming.Messaging;

/// <summary>Provisional intake outcome; neither value proves the caller's transaction committed.</summary>
public enum InboxReceiveResult
{
    /// <summary>This transaction stored the delivery.</summary>
    Queued = 1,

    /// <summary>An equivalent delivery is already stored, whatever its state.</summary>
    AlreadyReceived = 2,
}
