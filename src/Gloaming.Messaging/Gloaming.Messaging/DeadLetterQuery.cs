namespace Gloaming.Messaging;

/// <summary>Asks for one page of dead letters, without a total count or a snapshot across
/// pages.</summary>
public sealed record DeadLetterQuery
{
    /// <summary>The most items the page returns.</summary>
    /// <remarks>From 1 through <see cref="DeadLetterPageRequest.MaxPageSize"/>; 50 by
    /// default.</remarks>
    public int PageSize { get; init; } = 50;

    /// <summary>The exact failure code to filter on, or null, the default, for every code.</summary>
    /// <remarks>A code that <see cref="MessagingFailureRules.AdmitCode"/> refuses is
    /// refused.</remarks>
    public string? FailureCode { get; init; }

    /// <summary>The continuation of the previous page, or null, the default, for the first
    /// page.</summary>
    /// <remarks>It comes from a page read from the same table, for the same route or subscription
    /// and producer, with the same code filter. It grants no authority.</remarks>
    public string? After { get; init; }
}
