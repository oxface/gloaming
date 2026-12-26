namespace Gloaming.Events.History;

/// <summary>The integrity rule that a history broke.</summary>
public enum EventHistoryFailure
{
    /// <summary>A position does not have the version that follows the previous one.</summary>
    UnexpectedVersion = 1,

    /// <summary>The history has fewer or more versions than the requested range.</summary>
    RangeMismatch = 2,

    /// <summary>A recorded time is before the previous version's.</summary>
    RecordedTimeRegression = 3,
}
