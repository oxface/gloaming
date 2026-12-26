namespace Gloaming.Messaging;

/// <summary>Asks for one page of dead letters, without a total count or a snapshot across
/// pages.</summary>
/// <param name="PageSize">One through 100 items, default 50.</param>
/// <param name="FailureCode">The exact code to filter on, or null for every code; a code that
/// <see cref="MessagingFailureRules.AdmitCode"/> refuses is refused.</param>
/// <param name="After">The continuation of a page read from the same table, for the same route or
/// subscription and producer, with the same code filter, or null for the first page; grants no
/// authority.</param>
public sealed record DeadLetterQuery(
    int PageSize = 50,
    string? FailureCode = null,
    string? After = null
);
