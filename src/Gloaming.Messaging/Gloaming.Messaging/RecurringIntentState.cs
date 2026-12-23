namespace Gloaming.Messaging;

/// <summary>Persisted lifecycle values. Released finite deliveries remain receiver-owned after stopping.</summary>
public enum RecurringIntentState
{
    /// <summary>Planning is permitted.</summary>
    Active = 1,

    /// <summary>Planning is disabled; bounded cancellation may remain.</summary>
    Stopping = 2,

    /// <summary>No pending finite occurrences remained at the final locked cancellation observation.</summary>
    Stopped = 3,
}
