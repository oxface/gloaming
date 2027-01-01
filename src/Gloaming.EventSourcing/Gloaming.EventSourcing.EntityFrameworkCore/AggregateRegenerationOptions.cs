namespace Gloaming.EventSourcing.EntityFrameworkCore;

/// <summary>How often a regeneration retries a lost race, and how long it waits between
/// attempts.</summary>
/// <remarks>One attempt and no delay unless set.</remarks>
public sealed record AggregateRegenerationOptions
{
    /// <summary>The most attempts, at least 1.</summary>
    /// <remarks>It bounds the repeats after a lost race. What the context's execution strategy repeats
    /// within an attempt does not count.</remarks>
    public int MaxAttempts { get; init; } = 1;

    /// <summary>The delay before the next attempt after a lost race.</summary>
    /// <remarks>It is not negative and at most <c>uint.MaxValue - 1</c> milliseconds.</remarks>
    public TimeSpan RetryDelay { get; init; } = TimeSpan.Zero;

    /// <summary>The database's rule for a unique violation, which makes a lost insert of missing
    /// state count as a lost race.</summary>
    /// <remarks>Null recognizes SQLSTATE 23505 only, as Npgsql reports it; set it on SQL Server.
    /// SQLite needs none: its single writer prevents the race. A classifier that throws recognizes
    /// nothing: the save's own failure is thrown and the attempt is not retried.</remarks>
    public IUniqueViolationClassifier? UniqueViolations { get; init; }
}
