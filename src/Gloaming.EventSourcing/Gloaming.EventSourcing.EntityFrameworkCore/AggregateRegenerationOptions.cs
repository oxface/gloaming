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
    /// <remarks>Null recognizes SQLSTATE 23505 only, as Npgsql reports it. On SQL Server, set it
    /// to the classifier of the package <c>Gloaming.EventSourcing.EntityFrameworkCore.SqlServer</c>.
    /// SQLite needs none: its single writer prevents the race. Without the rule that the database
    /// needs, or when the classifier throws, the save's own failure counts as no lost race, and
    /// <see cref="MaxAttempts"/> doesn't repeat it. An execution strategy of the context can.</remarks>
    public IUniqueViolationClassifier? UniqueViolations { get; init; }
}
