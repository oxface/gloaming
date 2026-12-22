namespace Gloaming.EventSourcing.EntityFrameworkCore;

/// <summary>Consumer-selected finite retry policy. Defaults to one attempt without delay.</summary>
public sealed record AggregateRegenerationOptions
{
    /// <summary>Positive finite attempt budget for recognized native regeneration conflicts.</summary>
    public int MaxAttempts { get; init; } = 1;

    /// <summary>Nonnegative delay before a recognized conflict is retried in a fresh attempt.</summary>
    public TimeSpan RetryDelay { get; init; } = TimeSpan.Zero;

    /// <summary>
    /// The database's unique-violation rule, which recognizes a lost insert of missing state as
    /// a conflict. Null recognizes SQLSTATE 23505 only, as Npgsql reports it; set it on SQL
    /// Server. SQLite needs none: its single writer prevents the race. A classifier that throws
    /// recognizes nothing: the save's own failure is thrown and the attempt is not retried.
    /// </summary>
    public IUniqueViolationClassifier? UniqueViolations { get; init; }
}
