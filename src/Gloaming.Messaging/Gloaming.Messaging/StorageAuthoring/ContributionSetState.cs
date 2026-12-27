namespace Gloaming.Messaging.StorageAuthoring;

/// <summary>The stored state of a contribution set.</summary>
/// <remarks>The numbers are the stored values.</remarks>
public enum ContributionSetState
{
    /// <summary>Accepting contributions.</summary>
    Open = 1,

    /// <summary>The required count was reached and the completion notice enqueued.</summary>
    Completed = 2,

    /// <summary>The set timed out and its outcome was enqueued.</summary>
    TimedOut = 3,
}
