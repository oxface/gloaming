namespace Gloaming.Messaging.StorageAuthoring;

/// <summary>The stored state of a recurring generation.</summary>
/// <remarks>The numbers are the stored values. Stopping does not recall an occurrence that was
/// already released.</remarks>
public enum RecurringIntentState
{
    /// <summary>Planning is permitted.</summary>
    Active = 1,

    /// <summary>Planning is disabled; pending occurrences may remain for a later stopping call to
    /// suppress.</summary>
    Stopping = 2,

    /// <summary>A stopping call left no pending occurrence.</summary>
    Stopped = 3,
}
